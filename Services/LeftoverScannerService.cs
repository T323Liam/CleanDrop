using System.IO;
using System.Text.RegularExpressions;
using CleanDrop.Models;
using Microsoft.Win32;

namespace CleanDrop.Services;

public partial class LeftoverScannerService
{
    private static readonly HashSet<string> ProtectedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft", "Windows", "WindowsApps", "Windows NT", "Windows Defender",
        "Common Files", "System32", "SysWOW64", "Temp", "Drivers", "Package Cache",
        "NVIDIA", "NVIDIA Corporation", "AMD", "Intel", "Realtek",
        "Google", "Mozilla", "Apple", "Adobe", "Valve", "Steam",
        "Packages", "Programs", "Start Menu", "Desktop", "Documents", "Downloads",
        "Pictures", "Videos", "Music", "Favorites", "OneDrive", "AppData",
        "Local", "Roaming", "LocalLow", "ProgramData", "Program Files", "Program Files (x86)",
        "Users", "Public", "Default", "All Users", "CleanDrop", "Microsoft.NET", "dotnet",
        "$Recycle.Bin", "System Volume Information"
    };

    private static readonly string[] ProtectedRoots = BuildProtectedRoots();

    private static string[] BuildProtectedRoots()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            localApp,
            string.IsNullOrWhiteSpace(localApp) ? "" : Path.Combine(localApp, "Programs"),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            userProfile,
            string.IsNullOrWhiteSpace(userProfile) ? "" : Path.Combine(userProfile, "Downloads"),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
            Path.GetTempPath(),
            Environment.GetEnvironmentVariable("OneDrive") ?? "",
            Environment.GetEnvironmentVariable("OneDriveCommercial") ?? "",
            Environment.GetEnvironmentVariable("OneDriveConsumer") ?? ""
        };

        return candidates
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p =>
            {
                try { return Path.GetFullPath(p).TrimEnd('\\'); }
                catch { return ""; }
            })
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public List<LeftoverItem> ScanLeftovers(InstalledApp app, bool includeInstallDir)
    {
        var results = new List<LeftoverItem>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var candidateTokens = BuildCandidateTokens(app.Name, app.Publisher, app.RegistryKeyPath, app.InstallLocation);

        void AddDirectoryIfSafe(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var full = Path.GetFullPath(path).TrimEnd('\\');
            if (!Directory.Exists(full) || IsProtectedDirectory(full) || seenPaths.Contains(full)) return;
            if (IsPathAncestorOfAny(full, seenPaths) || seenPaths.Any(p => full.StartsWith(p + "\\", StringComparison.OrdinalIgnoreCase)))
                return;

            seenPaths.Add(full);
            results.Add(new LeftoverItem
            {
                Kind = "Directory",
                Path = full,
                SizeBytes = CalculateDirSize(full)
            });
        }

        void AddFileIfSafe(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
            var full = Path.GetFullPath(path);
            if (seenPaths.Contains(full)) return;
            seenPaths.Add(full);
            long size = 0;
            try { size = new FileInfo(full).Length; } catch { }
            results.Add(new LeftoverItem
            {
                Kind = "File",
                Path = full,
                SizeBytes = size
            });
        }

        // 1. Install directory (if remaining or force-clean)
        if (includeInstallDir && IsSafeInstallDirectory(app.InstallLocation, app.Name, app.InstallLocationInferred))
        {
            AddDirectoryIfSafe(app.InstallLocation);
        }

        // 2. AppData & ProgramData folders
        var dataRoots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
        };

        foreach (var root in dataRoots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;

            foreach (var token in candidateTokens.AppTokens)
            {
                AddDirectoryIfSafe(Path.Combine(root, token));
            }

            if (!string.IsNullOrWhiteSpace(candidateTokens.PublisherToken))
            {
                var pubDir = Path.Combine(root, candidateTokens.PublisherToken);
                if (Directory.Exists(pubDir) && !IsProtectedDirectory(pubDir))
                {
                    foreach (var token in candidateTokens.AppTokens)
                    {
                        AddDirectoryIfSafe(Path.Combine(pubDir, token));
                    }
                }
            }
        }

        // 3. Desktop & Start Menu shortcuts
        var shortcutRoots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs")
        };

        foreach (var root in shortcutRoots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            try
            {
                foreach (var lnk in Directory.EnumerateFiles(root, "*.lnk", SearchOption.TopDirectoryOnly))
                {
                    var stem = Path.GetFileNameWithoutExtension(lnk);
                    if (MatchesAnyToken(stem, candidateTokens.AppTokens))
                    {
                        AddFileIfSafe(lnk);
                    }
                }

                foreach (var subDir in Directory.EnumerateDirectories(root))
                {
                    var dirName = Path.GetFileName(subDir);
                    if (MatchesAnyToken(dirName, candidateTokens.AppTokens) && !IsProtectedDirectory(subDir))
                    {
                        AddDirectoryIfSafe(subDir);
                    }
                }
            }
            catch { }
        }

        // 4. Registry Software keys + orphaned Uninstall key
        // Use RegistryView.Registry64 consistently and specify WOW6432Node explicitly to avoid double redirection
        var regBases = new (RegistryHive Hive, string SoftwarePath, string Prefix)[]
        {
            (RegistryHive.CurrentUser, "SOFTWARE", "HKEY_CURRENT_USER"),
            (RegistryHive.LocalMachine, "SOFTWARE", "HKEY_LOCAL_MACHINE"),
            (RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node", "HKEY_LOCAL_MACHINE")
        };

        foreach (var (hive, softwarePath, prefix) in regBases)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                using var softwareKey = baseKey.OpenSubKey(softwarePath);
                if (softwareKey == null) continue;

                foreach (var token in candidateTokens.AppTokens)
                {
                    if (ProtectedNames.Contains(token)) continue;
                    using var appSub = softwareKey.OpenSubKey(token);
                    if (appSub != null)
                    {
                        var regPath = $"{prefix}\\{softwarePath}\\{token}";
                        if (seenPaths.Add(regPath))
                        {
                            results.Add(new LeftoverItem { Kind = "Registry", Path = regPath, SizeBytes = 0 });
                        }
                    }
                }
            }
            catch { }
        }

        if (!string.IsNullOrWhiteSpace(app.RegistryKeyPath))
        {
            var fullUninstallReg = ResolveFullRegistryPath(app.RegistryKeyPath);
            if (fullUninstallReg != null && RegistryKeyExists(app.RegistryKeyPath) && seenPaths.Add(fullUninstallReg))
            {
                results.Add(new LeftoverItem { Kind = "Registry", Path = fullUninstallReg, SizeBytes = 0 });
            }
        }

        return results;
    }

    public static bool RegistryKeyExists(string shortPath)
    {
        try
        {
            var (hive, view, subKey) = ParseShortRegistryPath(shortPath);
            if (subKey == null) return false;
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var key = baseKey.OpenSubKey(subKey);
            return key != null;
        }
        catch
        {
            return false;
        }
    }

    public static string? ResolveFullRegistryPath(string shortPath)
    {
        if (shortPath.StartsWith("HKLM32\\", StringComparison.OrdinalIgnoreCase))
        {
            var rest = shortPath["HKLM32\\".Length..];
            if (rest.StartsWith("SOFTWARE\\", StringComparison.OrdinalIgnoreCase))
                rest = "SOFTWARE\\WOW6432Node\\" + rest["SOFTWARE\\".Length..];
            return "HKEY_LOCAL_MACHINE\\" + rest;
        }
        if (shortPath.StartsWith("HKLM\\", StringComparison.OrdinalIgnoreCase))
            return "HKEY_LOCAL_MACHINE\\" + shortPath["HKLM\\".Length..];
        if (shortPath.StartsWith("HKCU\\", StringComparison.OrdinalIgnoreCase))
            return "HKEY_CURRENT_USER\\" + shortPath["HKCU\\".Length..];
        return null;
    }

    public static (RegistryHive Hive, RegistryView View, string? SubKey) ParseShortRegistryPath(string shortPath)
    {
        if (shortPath.StartsWith("HKLM32\\", StringComparison.OrdinalIgnoreCase))
            return (RegistryHive.LocalMachine, RegistryView.Registry32, shortPath["HKLM32\\".Length..]);
        if (shortPath.StartsWith("HKLM\\", StringComparison.OrdinalIgnoreCase))
            return (RegistryHive.LocalMachine, RegistryView.Registry64, shortPath["HKLM\\".Length..]);
        if (shortPath.StartsWith("HKCU\\", StringComparison.OrdinalIgnoreCase))
            return (RegistryHive.CurrentUser, RegistryView.Registry64, shortPath["HKCU\\".Length..]);
        return (RegistryHive.CurrentUser, RegistryView.Registry64, null);
    }

    private static (List<string> AppTokens, string? PublisherToken) BuildCandidateTokens(
        string appName, string publisher, string registryKeyPath, string installLocation)
    {
        var tokens = new List<string>();
        var cleaned = VersionSuffixRegex.Replace(appName, "").Trim();
        var cleanedNoParens = ParenRegex.Replace(cleaned, "").Trim();

        void TryAddToken(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            var candidate = raw.Trim();
            if (candidate.Length >= 3 &&
                !candidate.StartsWith('{') &&
                !ProtectedNames.Contains(candidate) &&
                !GenericFolderNames.Contains(candidate) &&
                !tokens.Contains(candidate, StringComparer.OrdinalIgnoreCase))
            {
                tokens.Add(candidate);
            }
        }

        TryAddToken(appName);
        TryAddToken(cleaned);
        TryAddToken(cleanedNoParens);

        if (!string.IsNullOrWhiteSpace(registryKeyPath))
        {
            var regLeaf = registryKeyPath.Split('\\').LastOrDefault();
            TryAddToken(regLeaf);
        }

        if (!string.IsNullOrWhiteSpace(installLocation))
        {
            var dirName = Path.GetFileName(installLocation.TrimEnd('\\'));
            if (!GenericFolderNames.Contains(dirName) && !VersionFolderRegex.IsMatch(dirName))
            {
                TryAddToken(dirName);
            }
        }

        string? pubToken = null;
        if (!string.IsNullOrWhiteSpace(publisher))
        {
            var p = CompanySuffixRegex.Replace(publisher, "").Trim(' ', ',', '.');
            if (p.Length >= 3 && !ProtectedNames.Contains(p))
                pubToken = p;
        }

        return (tokens, pubToken);
    }

    private static readonly HashSet<string> GenericFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "App", "Apps", "Application", "Applications", "Bin", "Client", "Desktop", "Setup", "Installer", "Program",
        "Current", "Core", "Tool", "Tools", "Utils", "Utilities", "Common", "Data", "File", "Files",
        "Release", "Debug", "Runtime", "Resource", "Resources", "Update", "Updater",
        "Win32", "Win64", "x64", "x86", "Media", "Game", "Games", "Cloud", "Drive",
        "Music", "Video", "Notes", "Studio", "Windows", "System", "Temp", "Cache",
        "Config", "Local", "User", "Users", "Public", "Home", "Work", "Download", "Downloads", "Software"
    };

    private static readonly Regex VersionFolderRegex = new(@"^v?\d+(\.\d+)+$", RegexOptions.Compiled);

    private static bool MatchesAnyToken(string target, List<string> tokens)
    {
        if (string.IsNullOrWhiteSpace(target)) return false;
        return tokens.Any(t =>
            target.Equals(t, StringComparison.OrdinalIgnoreCase) ||
            (t.Length >= 4 && (
                target.StartsWith(t + " ", StringComparison.OrdinalIgnoreCase) ||
                target.StartsWith(t + "-", StringComparison.OrdinalIgnoreCase) ||
                target.StartsWith(t + "_", StringComparison.OrdinalIgnoreCase) ||
                target.StartsWith(t + "(", StringComparison.OrdinalIgnoreCase))));
    }

    public static bool IsSafeInstallDirectory(string? installLocation, string appName, bool inferred = false)
    {
        if (string.IsNullOrWhiteSpace(installLocation)) return false;
        if (!Directory.Exists(installLocation)) return false;
        return !IsSharedVendorDirectory(installLocation!, appName, inferred);
    }

    public static bool IsProtectedDirectory(string fullPath)
    {
        string normalized;
        try
        {
            normalized = Path.GetFullPath(fullPath).TrimEnd('\\');
        }
        catch
        {
            return true;
        }

        var pathRoot = Path.GetPathRoot(normalized);
        if (!string.IsNullOrEmpty(pathRoot) &&
            normalized.Equals(pathRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (var root in ProtectedRoots)
        {
            if (normalized.Equals(root, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        var folderName = Path.GetFileName(normalized);
        if (string.IsNullOrWhiteSpace(folderName) || ProtectedNames.Contains(folderName))
            return true;

        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\');
        if (!string.IsNullOrWhiteSpace(winDir) &&
            (normalized.Equals(winDir, StringComparison.OrdinalIgnoreCase) ||
             normalized.StartsWith(winDir + "\\", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    private static bool NameMatchesDirectory(string appName, string dirName)
    {
        if (string.IsNullOrWhiteSpace(appName) || string.IsNullOrWhiteSpace(dirName)) return false;
        var cleaned = ParenRegex.Replace(VersionSuffixRegex.Replace(appName, ""), "").Trim();
        return appName.Contains(dirName, StringComparison.OrdinalIgnoreCase) ||
               (!string.IsNullOrWhiteSpace(cleaned) && dirName.Contains(cleaned, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsSharedVendorDirectory(string installLocation, string appName, bool inferred = false)
    {
        if (IsProtectedDirectory(installLocation)) return true;

        string normalized;
        try
        {
            normalized = Path.GetFullPath(installLocation).TrimEnd('\\');
        }
        catch
        {
            return true;
        }

        var dirName = Path.GetFileName(normalized);
        if (inferred && GenericFolderNames.Contains(dirName))
            return true;

        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles).TrimEnd('\\');
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86).TrimEnd('\\');
        var localPrograms = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs").TrimEnd('\\');
        var parent = (Path.GetDirectoryName(normalized) ?? "").TrimEnd('\\');
        var pathRoot = (Path.GetPathRoot(normalized) ?? "").TrimEnd('\\');

        bool isTopLevelContainer =
            parent.Equals(pf, StringComparison.OrdinalIgnoreCase) ||
            parent.Equals(pf86, StringComparison.OrdinalIgnoreCase) ||
            parent.Equals(localPrograms, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrEmpty(pathRoot) && parent.Equals(pathRoot, StringComparison.OrdinalIgnoreCase));

        if (isTopLevelContainer && !NameMatchesDirectory(appName, dirName))
        {
            bool hasUninstaller = File.Exists(Path.Combine(normalized, "unins000.exe")) ||
                                  File.Exists(Path.Combine(normalized, "uninstall.exe"));
            if (inferred && !hasUninstaller)
                return true;

            try
            {
                if (Directory.GetDirectories(normalized).Length > 1 && !hasUninstaller)
                    return true;
            }
            catch
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPathAncestorOfAny(string path, HashSet<string> existing)
    {
        return existing.Any(e => e.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase));
    }

    private static long CalculateDirSize(string dir)
    {
        try
        {
            long sum = 0;
            int count = 0;
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try
                {
                    sum += new FileInfo(file).Length;
                    if (++count >= 5000) break;
                }
                catch { }
            }
            return sum;
        }
        catch
        {
            return 0;
        }
    }

    private static readonly Regex VersionSuffixRegex = new(@"\s+(v?\d+(\.\d+)+|x64|x86|64-bit|32-bit)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ParenRegex = new(@"\s*\([^)]*\)\s*", RegexOptions.Compiled);

    private static readonly Regex CompanySuffixRegex = new(@"\b(Inc\.?|Corp\.?|Corporation|Ltd\.?|Co\.?,?\s*Ltd\.?|LLC|GmbH)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
}
