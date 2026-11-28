using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using CleanDrop.Models;
using Microsoft.Win32;

namespace CleanDrop.Services;

public partial class UninstallService
{
    private readonly LeftoverScannerService _leftoverScanner;
    private readonly SnapshotService _snapshotService;

    public UninstallService(LeftoverScannerService leftoverScanner, SnapshotService snapshotService)
    {
        _leftoverScanner = leftoverScanner;
        _snapshotService = snapshotService;
    }

    public async Task UninstallAsync(
        InstalledApp app,
        bool forceClean,
        bool interactiveFallback,
        Action<UninstallProgressEvent> onProgress,
        CancellationToken ct = default)
    {
        void Emit(string stage, int progress, string message, long freedBytes = 0, int leftoverCount = 0, string? snapshotId = null)
        {
            onProgress(new UninstallProgressEvent
            {
                AppId = app.Id,
                AppName = app.Name,
                Stage = stage,
                Progress = progress,
                Message = message,
                FreedBytes = freedBytes,
                LeftoverCount = leftoverCount,
                SnapshotId = snapshotId
            });
        }

        try
        {
            AppScannerService.RefineInstallerType(app);

            Emit("closing", 12, "正在停止关联服务与后台进程...");
            await StopAndRemoveAppServicesAsync(app);
            await TerminateAppProcessesAsync(app);

            bool usedDirectClean = forceClean;

            // For custom installers that do not support silent flags (e.g. ToDesk, Feishu, Jianying),
            // never launch their GUI uninst.exe in default one-click mode — go straight to zero-popup direct clean.
            if (!forceClean && !interactiveFallback && app.Source != "Store" && !app.SilentSupported)
            {
                usedDirectClean = true;
                Emit("uninstalling", 38, "检测到自定义安装器，已启用零弹窗后台直清模式...");
                await Task.Delay(250, ct);
            }
            else if (!forceClean)
            {
                Emit("uninstalling", 38, interactiveFallback
                    ? "正在运行原生卸载器，完成后将自动清理残留..."
                    : "正在隐藏桌面中静默卸载主程序...");

                var (ok, needsManual, errorMsg) = await RunUninstallerAsync(app, interactiveFallback, ct);

                if (needsManual && !interactiveFallback && app.Source != "Store")
                {
                    // Silent uninstaller tried to block on a hidden popup or failed — seamlessly take over with direct clean
                    usedDirectClean = true;
                    Emit("uninstalling", 52, "卸载器尝试阻塞，已自动接管为零弹窗深度直清...");
                    await StopAndRemoveAppServicesAsync(app);
                    await TerminateAppProcessesAsync(app);
                }
                else if (needsManual)
                {
                    Emit("needs_manual", 40, errorMsg ?? "该卸载器不支持无弹窗静默卸载，可选择原生卸载或强力清理");
                    return;
                }
                else if (!ok)
                {
                    if (!interactiveFallback && app.Source != "Store")
                    {
                        usedDirectClean = true;
                        Emit("uninstalling", 52, "静默卸载器异常退出，已自动切换为零弹窗深度直清...");
                        await TerminateAppProcessesAsync(app);
                    }
                    else
                    {
                        Emit("failed", 0, errorMsg ?? "后台卸载未能成功完成");
                        return;
                    }
                }
            }
            else
            {
                Emit("uninstalling", 38, "跳过原版卸载器，直接进入零弹窗强力清理...");
            }

            Emit("scanning", 68, "正在深度扫描目录、快捷方式、自启动与注册表残留...");
            // Give installer / OS handles a brief moment to release locks
            await Task.Delay(450, ct);

            CleanStartupRunEntries(app);

            var includeInstallDir = usedDirectClean || app.Source != "Store";
            var leftovers = await Task.Run(() => _leftoverScanner.ScanLeftovers(app, includeInstallDir), ct);

            Emit("cleaning", 86, $"发现 {leftovers.Count} 项残留，正在生成快照并移入回收站...");
            var baseFreed = app.SizeBytes;
            var snapshot = await _snapshotService.ExecuteCleanupWithSnapshotAsync(app, leftovers, baseFreed);

            Emit("completed", 100, "卸载与深度清理完成", snapshot.FreedBytes, leftovers.Count, snapshot.Id);
        }
        catch (OperationCanceledException)
        {
            Emit("failed", 0, "操作已取消");
        }
        catch (Exception ex)
        {
            Emit("failed", 0, $"卸载出错：{ex.Message}");
        }
    }

    private static Task StopAndRemoveAppServicesAsync(InstalledApp app)
    {
        return Task.Run(() =>
        {
            if (string.IsNullOrWhiteSpace(app.InstallLocation) || !Directory.Exists(app.InstallLocation))
                return;

            var installDir = Path.GetFullPath(app.InstallLocation).TrimEnd('\\') + "\\";
            var windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";
            if (installDir.StartsWith(windowsDir, StringComparison.OrdinalIgnoreCase))
                return;

            var matchedServices = new List<string>();
            try
            {
                using var servicesKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
                if (servicesKey == null) return;

                foreach (var svcName in servicesKey.GetSubKeyNames())
                {
                    try
                    {
                        using var sub = servicesKey.OpenSubKey(svcName);
                        var rawImagePath = sub?.GetValue("ImagePath")?.ToString();
                        if (string.IsNullOrWhiteSpace(rawImagePath)) continue;

                        var expanded = Environment.ExpandEnvironmentVariables(rawImagePath).Trim();
                        var (exePath, _) = SplitCommand(expanded);
                        if (string.IsNullOrWhiteSpace(exePath)) continue;

                        var fullExe = Path.GetFullPath(exePath);
                        if (fullExe.StartsWith(installDir, StringComparison.OrdinalIgnoreCase))
                        {
                            matchedServices.Add(svcName);
                        }
                    }
                    catch { }
                }
            }
            catch { }

            foreach (var svcName in matchedServices)
            {
                RunHiddenUtility("sc.exe", $"stop \"{svcName}\"", 8000);
                RunHiddenUtility("sc.exe", $"delete \"{svcName}\"", 5000);
            }
        });
    }

    private static void CleanStartupRunEntries(InstalledApp app)
    {
        if (string.IsNullOrWhiteSpace(app.InstallLocation)) return;
        var installDir = Path.GetFullPath(app.InstallLocation).TrimEnd('\\') + "\\";

        var targets = new (RegistryKey Root, string SubPath)[]
        {
            (Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run"),
            (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run")
        };

        foreach (var (root, subPath) in targets)
        {
            try
            {
                using var key = root.OpenSubKey(subPath, writable: true);
                if (key == null) continue;

                foreach (var valueName in key.GetValueNames())
                {
                    try
                    {
                        var val = key.GetValue(valueName)?.ToString();
                        if (string.IsNullOrWhiteSpace(val)) continue;
                        var expanded = Environment.ExpandEnvironmentVariables(val);
                        if (expanded.Contains(installDir, StringComparison.OrdinalIgnoreCase))
                        {
                            key.DeleteValue(valueName, throwOnMissingValue: false);
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }
    }

    private static void RunHiddenUtility(string fileName, string arguments, int timeoutMs)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });
            proc?.WaitForExit(timeoutMs);
        }
        catch { }
    }

    private static Task TerminateAppProcessesAsync(InstalledApp app)
    {
        return Task.Run(() =>
        {
            if (string.IsNullOrWhiteSpace(app.InstallLocation) || !Directory.Exists(app.InstallLocation))
                return;

            var installDir = Path.GetFullPath(app.InstallLocation).TrimEnd('\\') + "\\";
            var currentPid = Environment.ProcessId;

            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    if (proc.Id == currentPid || proc.Id <= 4) continue;
                    var path = proc.MainModule?.FileName;
                    if (!string.IsNullOrWhiteSpace(path) &&
                        path.StartsWith(installDir, StringComparison.OrdinalIgnoreCase))
                    {
                        if (proc.CloseMainWindow())
                        {
                            if (!proc.WaitForExit(1500))
                                proc.Kill(entireProcessTree: true);
                        }
                        else
                        {
                            proc.Kill(entireProcessTree: true);
                        }
                    }
                }
                catch { }
                finally
                {
                    proc.Dispose();
                }
            }
        });
    }

    private static async Task<(bool Ok, bool NeedsManual, string? Error)> RunUninstallerAsync(
        InstalledApp app, bool interactive, CancellationToken ct)
    {
        if (app.Source == "Store" && !string.IsNullOrWhiteSpace(app.PackageFullName))
        {
            return await RunStoreUninstallAsync(app.PackageFullName, ct);
        }

        var (fileName, arguments, isSilentAttempt) = BuildUninstallCommand(app, interactive);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return (false, true, "未找到有效的卸载命令，建议使用强力清理");
        }

        // For non-interactive desktop .exe uninstallers (NSIS/Inno/Squirrel/Chromium/WiX/InstallShield/etc.),
        // run inside an isolated hidden Win32 desktop + Job Object so no popup or child-process window can ever appear on screen.
        bool useHiddenDesktop = !interactive
            && !fileName.Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase)
            && !fileName.Equals("winget", StringComparison.OrdinalIgnoreCase)
            && !fileName.Equals("winget.exe", StringComparison.OrdinalIgnoreCase)
            && !app.InstallerType.Equals("ClickToRun", StringComparison.OrdinalIgnoreCase);

        if (useHiddenDesktop)
        {
            var isolated = await HiddenDesktopRunner.RunIsolatedAsync(
                fileName,
                arguments,
                TimeSpan.FromSeconds(45),
                ct);

            if (isolated.TimedOut)
            {
                return (false, true, isolated.Error ?? "静默卸载超时（可能卡在隐藏弹窗）");
            }

            if (isolated.CompletedCleanly && isolated.ExitCode is 0 or 3010 or 1605 or 1641)
            {
                return (true, false, null);
            }

            return (false, true, isolated.Error ?? $"静默卸载退出码：{isolated.ExitCode}");
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = interactive,
                CreateNoWindow = !interactive,
                WindowStyle = interactive ? ProcessWindowStyle.Normal : ProcessWindowStyle.Hidden
            };

            using var proc = Process.Start(psi);
            if (proc == null)
                return (false, false, "无法启动卸载程序");

            var timeout = interactive ? TimeSpan.FromMinutes(10) : TimeSpan.FromSeconds(90);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);

            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return (false, true, "后台卸载超时，可能正在等待弹窗确认");
            }

            // Exit code 0 or 3010 (reboot required) or 1605 (already uninstalled) are acceptable for MSI/installers
            if (proc.ExitCode is 0 or 3010 or 1605 or 1641)
                return (true, false, null);

            if (!interactive && !app.SilentSupported)
                return (false, true, $"静默尝试退出码 {proc.ExitCode}，可尝试原生卸载或强力清理");

            return (false, false, $"卸载程序返回异常退出码：{proc.ExitCode}");
        }
        catch (Exception ex)
        {
            return (false, !interactive, ex.Message);
        }
    }

    private static async Task<(bool Ok, bool NeedsManual, string? Error)> RunStoreUninstallAsync(string packageFullName, CancellationToken ct)
    {
        var safePkg = packageFullName.Replace("'", "''");
        var script = $"Remove-AppxPackage -Package '{safePkg}' -ErrorAction Stop";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };

        using var proc = Process.Start(psi);
        if (proc == null) return (false, false, "无法调用 PowerShell 卸载商店应用");

        var err = await proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        return proc.ExitCode == 0
            ? (true, false, null)
            : (false, false, string.IsNullOrWhiteSpace(err) ? "商店应用卸载失败" : err.Trim());
    }

    private static (string FileName, string Arguments, bool IsSilent) BuildUninstallCommand(InstalledApp app, bool interactive)
    {
        if (interactive)
        {
            return SplitCommand(string.IsNullOrWhiteSpace(app.UninstallString) ? app.QuietUninstallString : app.UninstallString)
                is var (f, a) ? (f, a, false) : ("", "", false);
        }

        if (!string.IsNullOrWhiteSpace(app.QuietUninstallString))
        {
            var (qf, qa) = SplitCommand(app.QuietUninstallString);
            return (qf, qa, true);
        }

        var raw = app.UninstallString;
        if (string.IsNullOrWhiteSpace(raw)) return ("", "", false);

        if (app.InstallerType == "MSI")
        {
            var m = MsiGuidRegex().Match(raw);
            if (m.Success)
            {
                return ("msiexec.exe", $"/x {m.Value} /qn /norestart", true);
            }
        }

        var (exe, existingArgs) = SplitCommand(raw);
        if (string.IsNullOrWhiteSpace(exe)) return ("", "", false);

        return app.InstallerType switch
        {
            "Inno" => (exe, AppendIfMissing(existingArgs, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART"), true),
            "NSIS" => (exe, AppendIfMissing(existingArgs, "/S"), true),
            "Squirrel" => (exe, AppendIfMissing(existingArgs, "--uninstall -s"), true),
            "Chromium" => (exe, AppendIfMissing(existingArgs, "--force-uninstall"), true),
            "ClickToRun" => (exe, AppendIfMissing(existingArgs, "DisplayLevel=False"), true),
            "WinGet" => (exe, AppendIfMissing(existingArgs, "--silent --accept-source-agreements"), true),
            "DPInst" => (exe, AppendIfMissing(existingArgs, "/S /Q"), true),
            "WiX" => (exe, AppendIfMissing(existingArgs, "/quiet /norestart"), true),
            "InstallShield" => (exe, AppendIfMissing(existingArgs, "/s"), true),
            "CustomSilent" => (exe, existingArgs, true),
            _ => (exe, existingArgs, false)
        };
    }

    private static string AppendIfMissing(string existingArgs, string silentArgs)
    {
        if (string.IsNullOrWhiteSpace(existingArgs)) return silentArgs;
        return $"{existingArgs} {silentArgs}";
    }

    private static (string FileName, string Arguments) SplitCommand(string command)
    {
        var trimmed = command.Trim();
        if (string.IsNullOrWhiteSpace(trimmed)) return ("", "");

        if (trimmed.StartsWith('"'))
        {
            var end = trimmed.IndexOf('"', 1);
            if (end > 1)
            {
                var file = Environment.ExpandEnvironmentVariables(trimmed[1..end]);
                var args = trimmed[(end + 1)..].Trim();
                return (file, args);
            }
        }

        var exeIdx = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIdx > 0)
        {
            var splitPos = exeIdx + 4;
            var file = Environment.ExpandEnvironmentVariables(trimmed[..splitPos].Trim('"'));
            var args = trimmed[splitPos..].Trim();
            return (file, args);
        }

        var spaceIdx = trimmed.IndexOf(' ');
        if (spaceIdx > 0)
        {
            return (Environment.ExpandEnvironmentVariables(trimmed[..spaceIdx]), trimmed[(spaceIdx + 1)..].Trim());
        }

        return (Environment.ExpandEnvironmentVariables(trimmed), "");
    }

    [GeneratedRegex(@"\{[0-9A-Fa-f]{8}-([0-9A-Fa-f]{4}-){3}[0-9A-Fa-f]{12}\}")]
    private static partial Regex MsiGuidRegex();
}
