using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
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

    public async Task<CleanupSnapshot> ExecuteCleanupWithSnapshotAsync(
        InstalledApp app,
        List<LeftoverItem> leftovers,
        long extraFreedBytes)
    {
        var snapshot = new CleanupSnapshot
        {
            AppName = app.Name,
            Publisher = app.Publisher,
            FreedBytes = extraFreedBytes
        };

        var snapDir = Path.Combine(_snapshotsRoot, snapshot.Id);
        Directory.CreateDirectory(snapDir);

        int regIndex = 0;

        foreach (var item in leftovers)
        {
            if (item.Kind == "Registry")
            {
                var backupFile = Path.Combine(snapDir, $"reg_{regIndex++}.reg");
                if (await ExportRegistryKeyAsync(item.Path, backupFile))
                {
                    snapshot.RegistryBackupFiles.Add(backupFile);
                    if (DeleteRegistryKey(item.Path))
                    {
                        snapshot.RegistryKeysRemoved.Add(item.Path);
                    }
                }
            }
            else if (item.Kind is "File" or "Directory")
            {
                if (MoveToRecycleBin(item.Path))
                {
                    snapshot.RecycledPaths.Add(item.Path);
                    snapshot.FreedBytes += item.SizeBytes;
                }
            }
        }

        SaveSnapshot(snapshot);
        return snapshot;
    }

    public async Task<(bool Success, string Message, CleanupSnapshot? Snapshot)> RestoreSnapshotAsync(string snapshotId)
    {
        var list = GetSnapshots();
        var target = list.FirstOrDefault(s => s.Id == snapshotId);
        if (target == null)
            return (false, "未找到对应的清理记录", null);

        if (target.Restored)
            return (true, "该记录已还原过", target);

        int restoredReg = 0;
        foreach (var regFile in target.RegistryBackupFiles)
        {
            if (File.Exists(regFile) && await ImportRegistryFileAsync(regFile))
            {
                restoredReg++;
            }
        }

        int restoredFiles = 0;
        if (target.RecycledPaths.Count > 0)
        {
            restoredFiles = await RestoreFromRecycleBinAsync(target.RecycledPaths);
        }

        int totalItems = target.RecycledPaths.Count + target.RegistryBackupFiles.Count;
        if (totalItems > 0 && restoredFiles == 0 && restoredReg == 0)
        {
            return (false, "未能还原任何项目（文件可能已从回收站清空或目标路径已存在）", target);
        }

        CleanupSnapshot updatedTarget = target;
        lock (_lock)
        {
            var latestList = GetSnapshots();
            var latestTarget = latestList.FirstOrDefault(s => s.Id == snapshotId);
            if (latestTarget != null)
            {
                latestTarget.Restored = true;
                updatedTarget = latestTarget;
                SaveAllSnapshots(latestList);
            }
            else
            {
                target.Restored = true;
            }
        }

        var msg = $"已还原 {restoredFiles} 项文件/目录，{restoredReg} 项注册表快照";
        return (true, msg, updatedTarget);
    }

    public int ClearAllSnapshots()
    {
        lock (_lock)
        {
            var existing = GetSnapshots();
            int count = existing.Count;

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
        List<string>? evictedIds = null;
        lock (_lock)
        {
            var list = GetSnapshots();
            list.Insert(0, snapshot);
            if (list.Count > 50)
            {
                evictedIds = list.Skip(50).Select(s => s.Id).ToList();
                list = list.Take(50).ToList();
            }
            SaveAllSnapshots(list);
        }

        if (evictedIds != null)
        {
            foreach (var id in evictedIds)
            {
                try
                {
                    var dir = Path.Combine(_snapshotsRoot, id);
                    if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
                }
                catch { }
            }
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

    private static bool IsSafeRegArgument(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        foreach (var ch in value)
        {
            if (ch == '"' || char.IsControl(ch)) return false;
        }
        return true;
    }

    private static async Task<bool> ExportRegistryKeyAsync(string fullRegPath, string outputFile)
    {
        var cleanRegPath = fullRegPath.Trim().TrimEnd('\\');
        if (!IsSafeRegArgument(cleanRegPath) || !IsSafeRegArgument(outputFile))
            return false;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "reg.exe",
                Arguments = $"export \"{cleanRegPath}\" \"{outputFile}\" /y",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var proc = Process.Start(psi);
            if (proc == null) return false;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                await proc.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                proc.KillTree();
                return false;
            }
            return proc.ExitCode == 0 && File.Exists(outputFile);
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> ImportRegistryFileAsync(string regFile)
    {
        if (!IsSafeRegArgument(regFile) || !File.Exists(regFile))
            return false;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "reg.exe",
                Arguments = $"import \"{regFile}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var proc = Process.Start(psi);
            if (proc == null) return false;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                await proc.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                proc.KillTree();
                return false;
            }
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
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

    private static bool MoveToRecycleBin(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return false;

        var op = new SHFILEOPSTRUCT
        {
            wFunc = FO_DELETE,
            pFrom = path + "\0\0",
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_NOERRORUI | FOF_SILENT
        };

        int result = SHFileOperation(ref op);
        return result == 0 && !op.fAnyOperationsAborted;
    }

    private static Task<int> RestoreFromRecycleBinAsync(List<string> targetPaths)
    {
        return Task.Run(() =>
        {
            var normalizedTargets = new HashSet<string>(
                targetPaths
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Select(p =>
                    {
                        try { return Path.GetFullPath(p).TrimEnd('\\'); }
                        catch { return p.TrimEnd('\\'); }
                    }),
                StringComparer.OrdinalIgnoreCase);

            if (normalizedTargets.Count == 0) return 0;

            string? userSid = null;
            try { userSid = WindowsIdentity.GetCurrent().User?.Value; } catch { }

            // Collect drive roots referenced by the recycled paths
            var driveRoots = normalizedTargets
                .Select(p => Path.GetPathRoot(p))
                .Where(r => !string.IsNullOrWhiteSpace(r))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            // Parse $I metadata files directly so restoration is unaffected by
            // Explorer's "Hide extensions for known file types" and Windows UI locale
            var candidates = new List<(string OrigPath, string RPath, string IPath, long DeletedTime)>();

            foreach (var drive in driveRoots)
            {
                var binRoot = Path.Combine(drive!, "$Recycle.Bin");
                if (!Directory.Exists(binRoot)) continue;

                IEnumerable<string> sidDirs;
                if (!string.IsNullOrWhiteSpace(userSid) && Directory.Exists(Path.Combine(binRoot, userSid)))
                {
                    sidDirs = new[] { Path.Combine(binRoot, userSid) };
                }
                else
                {
                    try { sidDirs = Directory.GetDirectories(binRoot); }
                    catch { continue; }
                }

                foreach (var sidDir in sidDirs)
                {
                    IEnumerable<string> infoFiles;
                    try { infoFiles = Directory.EnumerateFiles(sidDir, "$I*"); }
                    catch { continue; }

                    foreach (var iPath in infoFiles)
                    {
                        if (!TryReadRecycleInfo(iPath, out var origPath, out var deletedTime))
                            continue;

                        var normOrig = origPath.TrimEnd('\\');
                        if (!normalizedTargets.Contains(normOrig))
                            continue;

                        var iName = Path.GetFileName(iPath);
                        if (string.IsNullOrEmpty(iName) || iName.Length < 2) continue;
                        var rPath = Path.Combine(sidDir, "$R" + iName.Substring(2));
                        if (!File.Exists(rPath) && !Directory.Exists(rPath))
                            continue;

                        candidates.Add((normOrig, rPath, iPath, deletedTime));
                    }
                }
            }

            int restored = 0;
            var restoredPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in candidates.OrderByDescending(c => c.DeletedTime))
            {
                if (restoredPaths.Contains(item.OrigPath))
                    continue;

                // Never overwrite an existing file or folder at the original path
                if (File.Exists(item.OrigPath) || Directory.Exists(item.OrigPath))
                    continue;

                try
                {
                    var parent = Path.GetDirectoryName(item.OrigPath);
                    if (!string.IsNullOrWhiteSpace(parent) && !Directory.Exists(parent))
                        Directory.CreateDirectory(parent);

                    if (Directory.Exists(item.RPath))
                    {
                        Directory.Move(item.RPath, item.OrigPath);
                    }
                    else if (File.Exists(item.RPath))
                    {
                        File.Move(item.RPath, item.OrigPath);
                    }
                    else
                    {
                        continue;
                    }

                    try { File.Delete(item.IPath); } catch { }
                    restoredPaths.Add(item.OrigPath);
                    restored++;
                }
                catch { }
            }

            return restored;
        });
    }

    private static bool TryReadRecycleInfo(string iFilePath, out string originalPath, out long deletedTime)
    {
        originalPath = string.Empty;
        deletedTime = 0;
        try
        {
            var data = File.ReadAllBytes(iFilePath);
            if (data.Length < 28) return false;

            long version = BitConverter.ToInt64(data, 0);
            deletedTime = BitConverter.ToInt64(data, 16);

            if (version == 2)
            {
                int charCount = BitConverter.ToInt32(data, 24);
                if (charCount <= 0 || charCount > 32768) return false;
                int byteLen = charCount * 2;
                if (28 + byteLen > data.Length) byteLen = data.Length - 28;
                originalPath = Encoding.Unicode.GetString(data, 28, byteLen).TrimEnd('\0');
                return !string.IsNullOrWhiteSpace(originalPath);
            }

            if (version == 1)
            {
                int byteLen = Math.Min(520, data.Length - 24);
                if (byteLen <= 0) return false;
                var raw = Encoding.Unicode.GetString(data, 24, byteLen);
                int nullIdx = raw.IndexOf('\0');
                originalPath = (nullIdx >= 0 ? raw[..nullIdx] : raw).Trim();
                return !string.IsNullOrWhiteSpace(originalPath);
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    private const int FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public int wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT lpFileOp);
}
