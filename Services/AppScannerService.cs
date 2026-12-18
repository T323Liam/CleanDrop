using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using CleanDrop.Models;
using Microsoft.Win32;

namespace CleanDrop.Services;

public partial class AppScannerService
{
    private readonly IconExtractorService _iconExtractor;

    private static readonly (RegistryHive Hive, RegistryView View, string SubKey, string HivePrefix)[] RegistrySources =
    {
        (RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", "HKLM"),
        (RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", "HKLM32"),
        (RegistryHive.CurrentUser, RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", "HKCU")
    };

    private static readonly HashSet<string> ExcludedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CleanDrop"
    };

    public AppScannerService(IconExtractorService iconExtractor)
    {
        _iconExtractor = iconExtractor;
    }

    /// <summary>
    /// Ultra-fast registry-only scan (GeekUninstaller-style, ~15-40ms).
    /// Zero directory recursion, zero binary signature reads, zero PowerShell spawn.
    /// Icons are populated immediately if present in disk cache; missing ones are filled asynchronously.
    /// </summary>
    public List<InstalledApp> ScanDesktopFast(CancellationToken ct = default)
    {
        var apps = new Dictionary<string, InstalledApp>(StringComparer.OrdinalIgnoreCase);

        foreach (var (hive, view, subKeyPath, hivePrefix) in RegistrySources)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var uninstallKey = baseKey.OpenSubKey(subKeyPath);
                if (uninstallKey == null) continue;

                foreach (var keyName in uninstallKey.GetSubKeyNames())
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        using var subKey = uninstallKey.OpenSubKey(keyName);
                        if (subKey == null) continue;

                        if (IsSystemOrPatchEntry(subKey, keyName)) continue;

                        var displayName = subKey.GetValue("DisplayName")?.ToString()?.Trim();
                        if (string.IsNullOrWhiteSpace(displayName) || ExcludedNames.Contains(displayName))
                            continue;

                        var uninstallString = subKey.GetValue("UninstallString")?.ToString()?.Trim() ?? string.Empty;
                        var quietUninstallString = subKey.GetValue("QuietUninstallString")?.ToString()?.Trim() ?? string.Empty;

                        if (string.IsNullOrWhiteSpace(uninstallString) && string.IsNullOrWhiteSpace(quietUninstallString))
                            continue;

                        var publisher = subKey.GetValue("Publisher")?.ToString()?.Trim() ?? string.Empty;
                        var version = subKey.GetValue("DisplayVersion")?.ToString()?.Trim() ?? string.Empty;
                        var installDate = FormatInstallDate(subKey.GetValue("InstallDate")?.ToString());
                        var installLocation = NormalizePath(subKey.GetValue("InstallLocation")?.ToString());
                        var displayIcon = subKey.GetValue("DisplayIcon")?.ToString()?.Trim() ?? string.Empty;
                        bool installLocationInferred = false;

                        if (string.IsNullOrWhiteSpace(installLocation))
                        {
                            installLocation = InferInstallLocationFast(uninstallString, displayIcon);
                            installLocationInferred = !string.IsNullOrWhiteSpace(installLocation);
                        }

                        long sizeBytes = 0;
                        var estVal = subKey.GetValue("EstimatedSize");
                        if (estVal is int estKb && estKb > 0)
                        {
                            sizeBytes = (long)estKb * 1024L;
                        }
                        else if (estVal is long estKbLong && estKbLong > 0)
                        {
                            sizeBytes = estKbLong * 1024L;
                        }

                        var (installerType, silentSupported) = DetectInstallerTypeFast(subKey, uninstallString, quietUninstallString);

                        var regFullPath = $"{hivePrefix}\\{subKeyPath}\\{keyName}";
                        var dedupeKey = $"{displayName.ToLowerInvariant()}|{version.ToLowerInvariant()}";

                        if (apps.ContainsKey(dedupeKey))
                            continue;

                        // Instant disk-cache hit only; misses are filled in parallel background pass
                        var cachedIcon = _iconExtractor.TryGetCachedIconDataUrl(displayIcon, uninstallString);

                        apps[dedupeKey] = new InstalledApp
                        {
                            Id = ComputeStableId(regFullPath),
                            Name = displayName,
                            Publisher = publisher,
                            Version = version,
                            InstallDate = installDate,
                            SizeBytes = sizeBytes,
                            Source = "Desktop",
                            InstallerType = installerType,
                            SilentSupported = silentSupported,
                            InstallLocation = installLocation,
                            InstallLocationInferred = installLocationInferred,
                            UninstallString = uninstallString,
                            QuietUninstallString = quietUninstallString,
                            DisplayIcon = displayIcon,
                            RegistryKeyPath = regFullPath,
                            IconDataUrl = cachedIcon
                        };
                    }
                    catch
                    {
                        // Skip unreadable subkeys
                    }
                }
            }
            catch
            {
                // Skip inaccessible hives
            }
        }

        return apps.Values
            .OrderByDescending(a => a.SizeBytes)
            .ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int SHLoadIndirectString(string pszSource, StringBuilder pszOutBuf, int cchOutBuf, IntPtr ppvReserved);

    private static string ResolveIndirectString(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        raw = raw.Trim();
        if (!raw.StartsWith("@{", StringComparison.Ordinal)) return raw;
        var sb = new StringBuilder(512);
        return SHLoadIndirectString(raw, sb, sb.Capacity, IntPtr.Zero) == 0 ? sb.ToString().Trim() : string.Empty;
    }

    /// <summary>
    /// Fast registry + AppxManifest scan for Microsoft Store apps (zero WinRT SDK dependency, ~30-80ms).
    /// </summary>
    public List<InstalledApp> ScanStoreFast(CancellationToken ct = default)
    {
        var results = new ConcurrentBag<InstalledApp>();

        try
        {
            const string repoKeyPath = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
            using var repoKey = Registry.CurrentUser.OpenSubKey(repoKeyPath);
            if (repoKey == null) return [];

            var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\');
            var entries = new List<(string FullName, string RegDisplayName, string InstallLocation)>();
            foreach (var subName in repoKey.GetSubKeyNames())
            {
                if (ct.IsCancellationRequested) break;
                try
                {
                    using var sub = repoKey.OpenSubKey(subName);
                    if (sub == null) continue;

                    var root = sub.GetValue("PackageRootFolder")?.ToString()?.Trim();
                    if (string.IsNullOrWhiteSpace(root)) continue;

                    // Skip inbox Windows system apps (use actual Windows directory, not hardcoded C:\Windows)
                    if (!string.IsNullOrWhiteSpace(winDir) &&
                        (root.StartsWith(winDir + @"\SystemApps", StringComparison.OrdinalIgnoreCase) ||
                         root.StartsWith(winDir + @"\SystemResources", StringComparison.OrdinalIgnoreCase) ||
                         root.StartsWith(winDir + @"\ImmersiveControlPanel", StringComparison.OrdinalIgnoreCase) ||
                         root.StartsWith(winDir + @"\PrintDialog", StringComparison.OrdinalIgnoreCase)))
                        continue;

                    var regDisplay = sub.GetValue("DisplayName")?.ToString() ?? string.Empty;
                    entries.Add((subName, regDisplay, root));
                }
                catch { }
            }

            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 6),
                CancellationToken = ct
            };

            Parallel.ForEach(entries, options, entry =>
            {
                try
                {
                    var fullName = entry.FullName;
                    var parts = fullName.Split('_');
                    var pkgName = parts.Length > 0 ? parts[0] : fullName;
                    var version = parts.Length > 1 ? parts[1] : string.Empty;

                    if (pkgName.StartsWith("Microsoft.Windows.", StringComparison.OrdinalIgnoreCase) ||
                        pkgName.StartsWith("Windows.", StringComparison.OrdinalIgnoreCase) ||
                        pkgName.StartsWith("Microsoft.VCLibs", StringComparison.OrdinalIgnoreCase) ||
                        pkgName.StartsWith("Microsoft.UI.Xaml", StringComparison.OrdinalIgnoreCase) ||
                        pkgName.StartsWith("Microsoft.NET.Native", StringComparison.OrdinalIgnoreCase) ||
                        pkgName.StartsWith("Microsoft.Services.", StringComparison.OrdinalIgnoreCase) ||
                        pkgName.StartsWith("Microsoft.WindowsAppRuntime", StringComparison.OrdinalIgnoreCase))
                        return;

                    var installLoc = entry.InstallLocation;
                    var (isSkip, manifestName, manifestPub, logoPath) = ReadAppxManifestMetadata(installLoc, pkgName);
                    if (isSkip) return;

                    var displayName = ResolveIndirectString(entry.RegDisplayName);
                    if (string.IsNullOrWhiteSpace(displayName) || displayName.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase))
                        displayName = manifestName;

                    var publisherDisplay = manifestPub;
                    if (displayName.Contains("CleanDrop", StringComparison.OrdinalIgnoreCase)) return;

                    string installDate = string.Empty;
                    try
                    {
                        if (Directory.Exists(installLoc))
                        {
                            var dt = Directory.GetCreationTime(installLoc);
                            if (dt.Year >= 2000)
                                installDate = dt.ToString("yyyy-MM-dd");
                        }
                    }
                    catch { }

                    results.Add(new InstalledApp
                    {
                        Id = ComputeStableId($"store:{fullName}"),
                        Name = displayName,
                        Publisher = publisherDisplay,
                        Version = version,
                        InstallDate = installDate,
                        SizeBytes = 0,
                        Source = "Store",
                        InstallerType = "Store",
                        SilentSupported = true,
                        InstallLocation = installLoc,
                        PackageFullName = fullName,
                        IconDataUrl = _iconExtractor.LoadImageFileAsDataUrl(logoPath)
                    });
                }
                catch
                {
                    // Skip inaccessible packages
                }
            });
        }
        catch
        {
            // Store scan failure should never break desktop app list
        }

        return results
            .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public string? ExtractIconForApp(InstalledApp app)
    {
        return _iconExtractor.ExtractIconDataUrl(app.DisplayIcon, app.InstallLocation, app.UninstallString);
    }

    /// <summary>
    /// On-demand binary signature detection called right before uninstalling a single Custom app.
    /// Keeps startup scan 100% disk-free while preserving full silent installer detection accuracy.
    /// </summary>
    public static void RefineInstallerType(InstalledApp app)
    {
        if (app.Source == "Store" || app.SilentSupported || app.InstallerType != "Custom")
            return;

        var exePath = IconExtractorService.ExtractExecutableFromCommand(app.UninstallString);
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return;

        try
        {
            var info = new FileInfo(exePath);
            if (info.Length > 25 * 1024 * 1024) return;

            int readLen = (int)Math.Min(info.Length, 256 * 1024);
            var buffer = new byte[readLen];
            using var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            int read = fs.Read(buffer, 0, readLen);
            var span = buffer.AsSpan(0, read);

            if (ContainsAscii(span, "Nullsoft"))
            {
                app.InstallerType = "NSIS";
                app.SilentSupported = true;
            }
            else if (ContainsAscii(span, "Inno Setup"))
            {
                app.InstallerType = "Inno";
                app.SilentSupported = true;
            }
            else if (ContainsAscii(span, "WiX Burn") || ContainsAscii(span, "WixBundle") || ContainsAscii(span, ".wixburn"))
            {
                app.InstallerType = "WiX";
                app.SilentSupported = true;
            }
            else if (ContainsAscii(span, "InstallShield"))
            {
                app.InstallerType = "InstallShield";
                app.SilentSupported = true;
            }
        }
        catch { }
    }

    public static long EstimateDirectorySizeSafe(string dir, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return 0;

        // Guard against scanning broad system root folders
        var normalized = dir.TrimEnd('\\');
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles).TrimEnd('\\');
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86).TrimEnd('\\');
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\');
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData).TrimEnd('\\');

        if (normalized.Equals(pf, StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals(pf86, StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals(win, StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals(localApp, StringComparison.OrdinalIgnoreCase) ||
            normalized.Length <= 3)
        {
            return 0;
        }

        try
        {
            long total = 0;
            int fileCount = 0;
            var stack = new Stack<string>();
            stack.Push(dir);
            while (stack.Count > 0)
            {
                if (ct.IsCancellationRequested)
                    return total;

                var current = stack.Pop();
                try
                {
                    foreach (var file in Directory.GetFiles(current))
                    {
                        try
                        {
                            total += new FileInfo(file).Length;
                            if (++fileCount >= 1200) return total;
                        }
                        catch { }
                    }
                }
                catch { }

                try
                {
                    foreach (var sub in Directory.GetDirectories(current))
                    {
                        try
                        {
                            if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                        }
                        catch { continue; }
                        stack.Push(sub);
                    }
                }
                catch { }
            }
            return total;
        }
        catch
        {
            return 0;
        }
    }

    private static (bool IsSkip, string DisplayName, string Publisher, string? LogoPath) ReadAppxManifestMetadata(
        string installLocation, string fallbackName)
    {
        string displayName = CleanStoreName(fallbackName);
        string publisher = string.Empty;
        string? logoPath = null;

        try
        {
            var manifestPath = Path.Combine(installLocation, "AppxManifest.xml");
            if (!File.Exists(manifestPath))
                return (true, displayName, publisher, null);

            var doc = XDocument.Load(manifestPath);

            // Skip framework / resource / non-app packages
            var props = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Properties");
            if (props != null)
            {
                var fw = props.Elements().FirstOrDefault(e => e.Name.LocalName == "Framework")?.Value?.Trim();
                if (string.Equals(fw, "true", StringComparison.OrdinalIgnoreCase))
                    return (true, displayName, publisher, null);

                var rp = props.Elements().FirstOrDefault(e => e.Name.LocalName == "ResourcePackage")?.Value?.Trim();
                if (string.Equals(rp, "true", StringComparison.OrdinalIgnoreCase))
                    return (true, displayName, publisher, null);

                var dn = props.Elements().FirstOrDefault(e => e.Name.LocalName == "DisplayName")?.Value?.Trim();
                if (!string.IsNullOrWhiteSpace(dn) && !dn.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase))
                    displayName = dn;

                var pd = props.Elements().FirstOrDefault(e => e.Name.LocalName == "PublisherDisplayName")?.Value?.Trim();
                if (!string.IsNullOrWhiteSpace(pd) && !pd.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase))
                    publisher = pd;

                var logoRel = props.Elements().FirstOrDefault(e => e.Name.LocalName == "Logo")?.Value?.Trim();
                if (!string.IsNullOrWhiteSpace(logoRel))
                {
                    logoPath = ResolveAppxLogoPath(installLocation, logoRel);
                }
            }

            if (string.IsNullOrWhiteSpace(publisher))
            {
                var identity = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Identity");
                var pubDn = identity?.Attribute("Publisher")?.Value;
                if (!string.IsNullOrWhiteSpace(pubDn))
                    publisher = ExtractPublisherCn(pubDn);
            }

            // Require at least one launchable Application entry (filters out extensions/codecs/bundles)
            bool hasApp = doc.Descendants().Any(e => e.Name.LocalName == "Application");
            if (!hasApp)
                return (true, displayName, publisher, null);
        }
        catch
        {
            return (true, displayName, publisher, null);
        }

        return (false, displayName, publisher, logoPath);
    }

    private static string? ResolveAppxLogoPath(string installLocation, string logoRel)
    {
        var direct = Path.Combine(installLocation, logoRel);
        if (File.Exists(direct)) return direct;

        var dir = Path.GetDirectoryName(direct);
        var stem = Path.GetFileNameWithoutExtension(direct);
        var ext = Path.GetExtension(direct);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return null;

        try
        {
            return Directory.EnumerateFiles(dir, $"{stem}*{ext}")
                .OrderByDescending(f => f.Contains("scale-200", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(f => f.Contains("scale-150", StringComparison.OrdinalIgnoreCase))
                .ThenBy(f => f.Length)
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private static string CleanStoreName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Store App";
        var parts = name.Split(new[] { '.' }, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 1 ? parts[^1] : name;
    }

    private static string ExtractPublisherCn(string dn)
    {
        var m = Regex.Match(dn, @"CN=([^,]+)");
        return m.Success ? m.Groups[1].Value.Trim('"') : dn;
    }

    private static bool IsSystemOrPatchEntry(RegistryKey subKey, string keyName)
    {
        if (subKey.GetValue("SystemComponent") is int sysComp && sysComp == 1)
            return true;

        var parentKey = subKey.GetValue("ParentKeyName")?.ToString();
        if (!string.IsNullOrWhiteSpace(parentKey))
            return true;

        var releaseType = subKey.GetValue("ReleaseType")?.ToString();
        if (!string.IsNullOrWhiteSpace(releaseType) &&
            (releaseType.Contains("Update", StringComparison.OrdinalIgnoreCase) ||
             releaseType.Contains("Hotfix", StringComparison.OrdinalIgnoreCase)))
            return true;

                        if (KbPatchRegex.IsMatch(keyName))
            return true;

        return false;
    }

    /// <summary>
    /// Pure in-memory string-based installer detection (zero disk I/O).
    /// </summary>
    private static (string Type, bool SilentSupported) DetectInstallerTypeFast(
        RegistryKey subKey, string uninstallString, string quietUninstallString)
    {
        var combined = $"{quietUninstallString} {uninstallString}";

        if (combined.Contains("msiexec", StringComparison.OrdinalIgnoreCase) ||
                        MsiGuidRegex.IsMatch(combined) ||
            (subKey.GetValue("WindowsInstaller") is int wi && wi == 1))
        {
            return ("MSI", true);
        }

        if (subKey.GetValue("Inno Setup: Setup Version") != null ||
            combined.Contains("unins000", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("unins001", StringComparison.OrdinalIgnoreCase))
        {
            return ("Inno", true);
        }

        if (combined.Contains("Update.exe", StringComparison.OrdinalIgnoreCase) &&
            combined.Contains("--uninstall", StringComparison.OrdinalIgnoreCase))
        {
            return ("Squirrel", true);
        }

        if (combined.Contains("setup.exe", StringComparison.OrdinalIgnoreCase) &&
            combined.Contains("--uninstall", StringComparison.OrdinalIgnoreCase))
        {
            return ("Chromium", true);
        }

        if (!string.IsNullOrWhiteSpace(quietUninstallString))
        {
            return ("Quiet", true);
        }

        if (combined.Contains("uninstall.exe", StringComparison.OrdinalIgnoreCase) &&
            (combined.Contains("NSIS", StringComparison.OrdinalIgnoreCase) || subKey.GetValue("NSIS:Language") != null))
        {
            return ("NSIS", true);
        }

        if (uninstallString.Contains("/S", StringComparison.Ordinal) ||
            uninstallString.Contains("/SILENT", StringComparison.OrdinalIgnoreCase) ||
            uninstallString.Contains("/VERYSILENT", StringComparison.OrdinalIgnoreCase) ||
            uninstallString.Contains("/quiet", StringComparison.OrdinalIgnoreCase))
        {
            return ("CustomSilent", true);
        }

        return ("Custom", false);
    }

    private static bool ContainsAscii(ReadOnlySpan<byte> haystack, string asciiSignature)
    {
        var needle = Encoding.ASCII.GetBytes(asciiSignature);
        return haystack.IndexOf(needle) >= 0;
    }

    private static string InferInstallLocationFast(string uninstallString, string displayIcon)
    {
        var exe = IconExtractorService.ExtractExecutableFromCommand(uninstallString);
        if (IsValidAppDirCandidateFast(exe))
            return Path.GetDirectoryName(exe)!;

        var iconExe = IconExtractorService.ExtractExecutableFromCommand(displayIcon);
        if (IsValidAppDirCandidateFast(iconExe))
            return Path.GetDirectoryName(iconExe)!;

        return string.Empty;
    }

    private static bool IsValidAppDirCandidateFast(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return false;
        var dir = Path.GetDirectoryName(exePath);
        if (string.IsNullOrWhiteSpace(dir)) return false;

        if (LeftoverScannerService.IsProtectedDirectory(dir))
            return false;

        return true;
    }

    private static string NormalizePath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        return Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"', ' ')).TrimEnd('\\');
    }

    private static string FormatInstallDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        raw = raw.Trim();
        if (raw.Length == 8 && int.TryParse(raw[..4], out _) && int.TryParse(raw[4..6], out _) && int.TryParse(raw[6..8], out _))
        {
            return $"{raw[..4]}-{raw[4..6]}-{raw[6..8]}";
        }
        return raw;
    }

    private static string ComputeStableId(string input)
    {
        return input.Sha256Hex(16);
    }

    private static readonly Regex MsiGuidRegex = new(@"\{[0-9A-Fa-f]{8}-([0-9A-Fa-f]{4}-){3}[0-9A-Fa-f]{12}\}", RegexOptions.Compiled);
    private static readonly Regex KbPatchRegex = new(@"^(KB\d+|Security Update|Update for)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
}
