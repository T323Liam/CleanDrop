using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace CleanDrop.Services;

public class IconExtractorService
{
    private readonly ConcurrentDictionary<string, string?> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _diskCacheDir;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string szFileName, int nIconIndex, IntPtr[]? phiconLarge, IntPtr[]? phiconSmall, uint nIcons);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public IconExtractorService()
    {
        _diskCacheDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CleanDrop",
            "icon-cache");
        try { Directory.CreateDirectory(_diskCacheDir); } catch { }
    }

    /// <summary>
    /// Fast path for instant first paint: only checks memory & disk cache using DisplayIcon/UninstallString
    /// without touching ExtractIconEx or scanning directories.
    /// </summary>
    public string? TryGetCachedIconDataUrl(string? displayIcon, string? uninstallString)
    {
        var candidate = ResolveFastIconKeyPath(displayIcon, uninstallString, out int iconIndex);
        if (string.IsNullOrWhiteSpace(candidate))
            return null;

        var cacheKey = $"{candidate}|{iconIndex}";
        if (_cache.TryGetValue(cacheKey, out var cached))
            return cached;

        var diskHit = TryReadDiskCache(cacheKey);
        if (diskHit != null)
        {
            _cache[cacheKey] = diskHit;
            return diskHit;
        }

        return null;
    }

    public string? ExtractIconDataUrl(string? displayIcon, string? installLocation, string? uninstallString)
    {
        var candidate = ResolveIconPath(displayIcon, installLocation, uninstallString, out int iconIndex);
        if (string.IsNullOrWhiteSpace(candidate) || !File.Exists(candidate))
            return null;

        var cacheKey = $"{candidate}|{iconIndex}";
        if (_cache.TryGetValue(cacheKey, out var cached))
            return cached;

        var diskHit = TryReadDiskCache(cacheKey);
        if (diskHit != null)
        {
            _cache[cacheKey] = diskHit;
            return diskHit;
        }

        var loaded = LoadIconAsBase64(candidate, iconIndex);
        _cache[cacheKey] = loaded;
        if (!string.IsNullOrEmpty(loaded))
        {
            TryWriteDiskCache(cacheKey, loaded);
        }
        return loaded;
    }

    public string? LoadImageFileAsDataUrl(string? imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
            return null;

        return _cache.GetOrAdd(imagePath, path =>
        {
            try
            {
                var bytes = File.ReadAllBytes(path);
                if (bytes.Length > 512 * 1024) return null;
                var ext = Path.GetExtension(path).ToLowerInvariant();
                var mime = ext switch
                {
                    ".png" => "image/png",
                    ".jpg" or ".jpeg" => "image/jpeg",
                    ".svg" => "image/svg+xml",
                    ".ico" => "image/x-icon",
                    _ => "image/png"
                };
                return $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
            }
            catch
            {
                return null;
            }
        });
    }

    private string GetDiskCacheFile(string cacheKey)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(cacheKey.ToLowerInvariant())))[..20];
        return Path.Combine(_diskCacheDir, $"{hash}.b64");
    }

    private string? TryReadDiskCache(string cacheKey)
    {
        try
        {
            var file = GetDiskCacheFile(cacheKey);
            if (File.Exists(file))
            {
                var text = File.ReadAllText(file);
                if (text.StartsWith("data:image/", StringComparison.Ordinal))
                    return text;
            }
        }
        catch { }
        return null;
    }

    private void TryWriteDiskCache(string cacheKey, string dataUrl)
    {
        try
        {
            var file = GetDiskCacheFile(cacheKey);
            File.WriteAllText(file, dataUrl);
        }
        catch { }
    }

    private static string? ResolveFastIconKeyPath(string? displayIcon, string? uninstallString, out int iconIndex)
    {
        iconIndex = 0;

        if (!string.IsNullOrWhiteSpace(displayIcon))
        {
            var raw = displayIcon.Trim();
            var commaIdx = raw.LastIndexOf(',');
            if (commaIdx > 0 && int.TryParse(raw[(commaIdx + 1)..].Trim(), out int idx))
            {
                iconIndex = idx;
                raw = raw[..commaIdx].Trim();
            }
            raw = raw.Trim('"', ' ');
            raw = Environment.ExpandEnvironmentVariables(raw);
            if (!string.IsNullOrWhiteSpace(raw)) return raw;
        }

        if (!string.IsNullOrWhiteSpace(uninstallString))
        {
            var exe = ExtractExecutableFromCommand(uninstallString);
            if (!string.IsNullOrWhiteSpace(exe) &&
                !exe.EndsWith("msiexec.exe", StringComparison.OrdinalIgnoreCase))
            {
                return exe;
            }
        }

        return null;
    }

    private static string? ResolveIconPath(string? displayIcon, string? installLocation, string? uninstallString, out int iconIndex)
    {
        iconIndex = 0;

        if (!string.IsNullOrWhiteSpace(displayIcon))
        {
            var raw = displayIcon.Trim();
            var commaIdx = raw.LastIndexOf(',');
            if (commaIdx > 0 && int.TryParse(raw[(commaIdx + 1)..].Trim(), out int idx))
            {
                iconIndex = idx;
                raw = raw[..commaIdx].Trim();
            }
            raw = raw.Trim('"', ' ');
            raw = Environment.ExpandEnvironmentVariables(raw);
            if (File.Exists(raw)) return raw;
        }

        if (!string.IsNullOrWhiteSpace(uninstallString))
        {
            var exe = ExtractExecutableFromCommand(uninstallString);
            if (!string.IsNullOrWhiteSpace(exe) && File.Exists(exe) &&
                !exe.EndsWith("msiexec.exe", StringComparison.OrdinalIgnoreCase))
            {
                return exe;
            }
        }

        if (!string.IsNullOrWhiteSpace(installLocation) && Directory.Exists(installLocation))
        {
            try
            {
                var exe = Directory.EnumerateFiles(installLocation, "*.exe", SearchOption.TopDirectoryOnly)
                    .FirstOrDefault(f => !Path.GetFileName(f).StartsWith("unins", StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(exe)) return exe;
            }
            catch { }
        }

        return null;
    }

    public static string? ExtractExecutableFromCommand(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var trimmed = command.Trim();
        if (trimmed.StartsWith('"'))
        {
            var end = trimmed.IndexOf('"', 1);
            if (end > 1) return Environment.ExpandEnvironmentVariables(trimmed[1..end]);
        }

        var exeIdx = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIdx > 0)
        {
            return Environment.ExpandEnvironmentVariables(trimmed[..(exeIdx + 4)].Trim('"'));
        }

        var spaceIdx = trimmed.IndexOf(' ');
        return Environment.ExpandEnvironmentVariables((spaceIdx > 0 ? trimmed[..spaceIdx] : trimmed).Trim('"'));
    }

    private static string? LoadIconAsBase64(string path, int iconIndex)
    {
        try
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext is ".png" or ".jpg" or ".jpeg")
            {
                var bytes = File.ReadAllBytes(path);
                if (bytes.Length <= 512 * 1024)
                    return $"data:image/{(ext == ".png" ? "png" : "jpeg")};base64,{Convert.ToBase64String(bytes)}";
            }

            if (ext == ".ico")
            {
                using var ico = new Icon(path, 48, 48);
                return IconToDataUrl(ico);
            }

            IntPtr[] large = new IntPtr[1];
            uint count = ExtractIconEx(path, iconIndex, large, null, 1);
            if (count > 0 && large[0] != IntPtr.Zero)
            {
                try
                {
                    using var ico = Icon.FromHandle(large[0]);
                    return IconToDataUrl(ico);
                }
                finally
                {
                    DestroyIcon(large[0]);
                }
            }

            using var assoc = Icon.ExtractAssociatedIcon(path);
            if (assoc != null)
                return IconToDataUrl(assoc);
        }
        catch { }

        return null;
    }

    private static string IconToDataUrl(Icon icon)
    {
        using var bmp = icon.ToBitmap();
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return $"data:image/png;base64,{Convert.ToBase64String(ms.ToArray())}";
    }
}
