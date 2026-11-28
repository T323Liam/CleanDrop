using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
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

        target.Restored = true;
        SaveAllSnapshots(list);

        var msg = $"已还原 {restoredFiles} 项文件/目录，{restoredReg} 项注册表快照";
        return (true, msg, target);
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
        lock (_lock)
        {
            var list = GetSnapshots();
            list.Insert(0, snapshot);
            if (list.Count > 50)
                list = list.Take(50).ToList();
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

    private static async Task<bool> ExportRegistryKeyAsync(string fullRegPath, string outputFile)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "reg.exe",
                Arguments = $"export \"{fullRegPath}\" \"{outputFile}\" /y",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return false;
            await proc.WaitForExitAsync();
            return proc.ExitCode == 0 && File.Exists(outputFile);
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> ImportRegistryFileAsync(string regFile)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "reg.exe",
                Arguments = $"import \"{regFile}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return false;
            await proc.WaitForExitAsync();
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
        var tcs = new TaskCompletionSource<int>();
        var thread = new Thread(() =>
        {
            int restored = 0;
            try
            {
                var shellType = Type.GetTypeFromProgID("Shell.Application");
                if (shellType == null)
                {
                    tcs.SetResult(0);
                    return;
                }

                dynamic? shell = Activator.CreateInstance(shellType);
                if (shell == null)
                {
                    tcs.SetResult(0);
                    return;
                }

                // 10 = ssfBITBUCKET (Recycle Bin)
                dynamic recycleBin = shell.NameSpace(10);
                dynamic items = recycleBin.Items();
                var targetSet = new HashSet<string>(targetPaths, StringComparer.OrdinalIgnoreCase);

                var toRestore = new List<dynamic>();
                foreach (dynamic item in items)
                {
                    try
                    {
                        string name = recycleBin.GetDetailsOf(item, 0);
                        string origFolder = recycleBin.GetDetailsOf(item, 1);
                        string fullOrig = Path.Combine(origFolder ?? "", name ?? "");
                        if (targetSet.Contains(fullOrig))
                        {
                            toRestore.Add(item);
                        }
                    }
                    catch { }
                }

                foreach (dynamic item in toRestore)
                {
                    try
                    {
                        item.InvokeVerb("undelete");
                        restored++;
                    }
                    catch { }
                }
            }
            catch { }

            tcs.SetResult(restored);
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return tcs.Task;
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
