using System.IO;
using System.Text.Json;
using CleanDrop.Models;
using Microsoft.Win32;

namespace CleanDrop.Services;

public class SnapshotService
{
    private readonly string _snapshotsRoot;
    private readonly string _indexFile;
    private readonly object _lock = new();

    public SnapshotService()
    {
        _snapshotsRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CleanDrop", "Snapshots");
        Directory.CreateDirectory(_snapshotsRoot);
        _indexFile = Path.Combine(_snapshotsRoot, "index.json");
    }

    public List<CleanupSnapshot> GetSnapshots()
    {
        lock (_lock)
        {
            if (!File.Exists(_indexFile)) return new List<CleanupSnapshot>();
            try
            {
                var json = File.ReadAllText(_indexFile);
                return JsonSerializer.Deserialize<List<CleanupSnapshot>>(json) ?? new List<CleanupSnapshot>();
            }
            catch
            {
                return new List<CleanupSnapshot>();
            }
        }
    }

    public Task<CleanupSnapshot> ExecuteCleanupWithSnapshotAsync(
        InstalledApp app,
        List<LeftoverItem> leftovers,
        long extraFreedBytes)
    {
        return Task.Run(() =>
        {
            var record = new CleanupSnapshot
            {
                AppName = app.Name,
                Publisher = app.Publisher,
                FreedBytes = extraFreedBytes
            };

            foreach (var item in leftovers)
            {
                if (item.Kind == "Registry")
                {
                    if (DeleteRegistryKey(item.Path))
                    {
                        record.RegistryKeysRemoved.Add(item.Path);
                    }
                }
                else if (item.Kind is "File" or "Directory")
                {
                    if (DeletePathPermanently(item.Path))
                    {
                        record.RecycledPaths.Add(item.Path);
                        record.FreedBytes += item.SizeBytes;
                    }
                }
            }

            SaveSnapshot(record);
            return record;
        });
    }

    public int ClearAllSnapshots()
    {
        lock (_lock)
        {
            var existing = GetSnapshots();
            int count = existing.Count;

            // Also clean up any legacy backup subdirectories from earlier versions
            try
            {
                if (Directory.Exists(_snapshotsRoot))
                {
                    foreach (var dir in Directory.GetDirectories(_snapshotsRoot))
                    {
                        try { Directory.Delete(dir, recursive: true); } catch { }
                    }
                }
            }
            catch { }

            SaveAllSnapshots(new List<CleanupSnapshot>());
            return count;
        }
    }

    private void SaveSnapshot(CleanupSnapshot snapshot)
    {
        lock (_lock)
        {
            var list = GetSnapshots();
            list.Insert(0, snapshot);
            if (list.Count > 100)
            {
                list = list.Take(100).ToList();
            }
            SaveAllSnapshots(list);
        }
    }

    private void SaveAllSnapshots(List<CleanupSnapshot> list)
    {
        lock (_lock)
        {
            var json = JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_indexFile, json);
        }
    }

    private static bool DeleteRegistryKey(string fullRegPath)
    {
        try
        {
            RegistryHive hive;
            string subPath;
            if (fullRegPath.StartsWith("HKEY_CURRENT_USER\\", StringComparison.OrdinalIgnoreCase))
            {
                hive = RegistryHive.CurrentUser;
                subPath = fullRegPath["HKEY_CURRENT_USER\\".Length..];
            }
            else if (fullRegPath.StartsWith("HKEY_LOCAL_MACHINE\\", StringComparison.OrdinalIgnoreCase))
            {
                hive = RegistryHive.LocalMachine;
                subPath = fullRegPath["HKEY_LOCAL_MACHINE\\".Length..];
            }
            else
            {
                return false;
            }

            var lastSlash = subPath.LastIndexOf('\\');
            if (lastSlash <= 0) return false;

            var parentPath = subPath[..lastSlash];
            var childName = subPath[(lastSlash + 1)..];

            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var parentKey = baseKey.OpenSubKey(parentPath, writable: true);
            if (parentKey == null) return false;

            parentKey.DeleteSubKeyTree(childName, throwOnMissingSubKey: false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool DeletePathPermanently(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                ClearReadOnly(path);
                File.Delete(path);
                return !File.Exists(path);
            }

            if (Directory.Exists(path))
            {
                // Safety guard: never delete a protected directory
                if (LeftoverScannerService.IsProtectedDirectory(path))
                    return false;

                DeleteDirectorySafe(path);
                return !Directory.Exists(path);
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    private static void DeleteDirectorySafe(string dir)
    {
        var attrs = File.GetAttributes(dir);
        if ((attrs & FileAttributes.ReparsePoint) != 0)
        {
            // Remove junction/symlink itself without traversing into target
            Directory.Delete(dir, recursive: false);
            return;
        }

        try
        {
            foreach (var file in Directory.GetFiles(dir))
            {
                try
                {
                    ClearReadOnly(file);
                    File.Delete(file);
                }
                catch { }
            }
        }
        catch { }

        try
        {
            foreach (var sub in Directory.GetDirectories(dir))
            {
                try
                {
                    DeleteDirectorySafe(sub);
                }
                catch { }
            }
        }
        catch { }

        try
        {
            ClearReadOnly(dir);
            Directory.Delete(dir, recursive: false);
        }
        catch { }
    }

    private static void ClearReadOnly(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System)) != 0)
            {
                File.SetAttributes(path, FileAttributes.Normal);
            }
        }
        catch { }
    }
}
