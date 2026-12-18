using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using CleanDrop.Models;
using CleanDrop.Services;
using Microsoft.Web.WebView2.Wpf;

namespace CleanDrop.Bridge;

public class WebMessageBridge : IDisposable
{
    private readonly WebView2 _webView;
    private readonly Window _window;
    private readonly Action<bool> _onThemeChanged;
    private readonly AppScannerService _appScanner;
    private readonly LeftoverScannerService _leftoverScanner;
    private readonly SnapshotService _snapshotService;
    private readonly UninstallService _uninstallService;
    private readonly ConcurrentDictionary<string, InstalledApp> _appsById = new();
    private readonly ConcurrentDictionary<string, byte> _activeUninstalls = new();
    private Task<List<InstalledApp>>? _initialScanTask;
    private CancellationTokenSource? _enrichCts;
    private bool _disposed;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public WebMessageBridge(
        WebView2 webView,
        Window window,
        AppScannerService appScanner,
        Task<List<InstalledApp>>? initialScanTask,
        Action<bool> onThemeChanged)
    {
        _webView = webView;
        _window = window;
        _onThemeChanged = onThemeChanged;

        _appScanner = appScanner;
        _initialScanTask = initialScanTask;
        _leftoverScanner = new LeftoverScannerService();
        _snapshotService = new SnapshotService();
        _uninstallService = new UninstallService(_leftoverScanner, _snapshotService);
    }

    public async Task HandleMessageAsync(string rawJson)
    {
        string? requestId = null;
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            var action = root.TryGetProperty("action", out var actProp) ? actProp.GetString() : null;
            requestId = root.TryGetProperty("requestId", out var reqProp) ? reqProp.GetString() : null;
            var payload = root.TryGetProperty("payload", out var payProp) ? payProp : default;

            if (string.IsNullOrWhiteSpace(action)) return;

            switch (action)
            {
                case "ui.ready":
                {
                    bool maximized = _window.Dispatcher.Invoke(() =>
                    {
                        if (_window is MainWindow mw)
                            mw.RevealWebView();
                        return _window.WindowState == WindowState.Maximized;
                    });
                    NotifyWindowState(maximized);
                    break;
                }

                case "window.minimize":
                    _window.Dispatcher.Invoke(() => _window.WindowState = WindowState.Minimized);
                    break;

                case "window.maximize":
                {
                    bool maximized = _window.Dispatcher.Invoke(() =>
                    {
                        _window.WindowState = _window.WindowState == WindowState.Maximized
                            ? WindowState.Normal
                            : WindowState.Maximized;
                        return _window.WindowState == WindowState.Maximized;
                    });
                    PostResponse(requestId, true, new { maximized });
                    break;
                }

                case "window.close":
                    _window.Dispatcher.Invoke(() => _window.Close());
                    break;

                case "window.drag":
                    _ = _window.Dispatcher.BeginInvoke(() =>
                    {
                        try
                        {
                            if (_window is MainWindow mw)
                                mw.StartNativeDrag();
                            else
                                _window.DragMove();
                        }
                        catch { }
                    });
                    break;

                case "window.resize":
                {
                    int hitTest = payload.ValueKind == JsonValueKind.Object &&
                                  payload.TryGetProperty("hitTest", out var htProp) &&
                                  htProp.TryGetInt32(out var ht) ? ht : 0;
                    _ = _window.Dispatcher.BeginInvoke(() =>
                    {
                        try
                        {
                            if (_window is MainWindow mw)
                                mw.StartNativeResize(hitTest);
                        }
                        catch { }
                    });
                    break;
                }

                case "theme.set":
                {
                    bool isDark = payload.ValueKind == JsonValueKind.Object &&
                                  payload.TryGetProperty("dark", out var d) && d.GetBoolean();
                    _window.Dispatcher.Invoke(() => _onThemeChanged(isDark));
                    break;
                }

                case "apps.scan":
                {
                    // Cancel any previous background enrichment pass (disposed inside its own finally)
                    var newCts = new CancellationTokenSource();
                    var prevCts = Interlocked.Exchange(ref _enrichCts, newCts);
                    try { prevCts?.Cancel(); } catch { }
                    var ct = newCts.Token;

                    // Phase 1: Instant registry-only desktop app list (~15-40ms)
                    var preScan = Interlocked.Exchange(ref _initialScanTask, null);
                    var apps = preScan != null
                        ? await preScan
                        : await Task.Run(() => _appScanner.ScanDesktopFast(ct), ct);

                    _appsById.Clear();
                    foreach (var app in apps)
                        _appsById[app.Id] = app;

                    // Immediately return desktop list so UI renders instantaneously
                    PostResponse(requestId, true, new { apps });

                    // Phase 2: Stream icons, native WinRT Store apps, and missing sizes in background
                    _ = EnrichAppsInBackgroundAsync(apps, newCts);
                    break;
                }

                case "apps.leftovers":
                {
                    var appId = payload.TryGetProperty("appId", out var idProp) ? idProp.GetString() ?? "" : "";
                    if (_appsById.TryGetValue(appId, out var app))
                    {
                        var items = await Task.Run(() => _leftoverScanner.ScanLeftovers(app, includeInstallDir: true));
                        PostResponse(requestId, true, new { items });
                    }
                    else
                    {
                        PostResponse(requestId, false, new { error = "未找到应用信息" });
                    }
                    break;
                }

                case "apps.uninstall":
                {
                    var appId = payload.TryGetProperty("appId", out var idProp) ? idProp.GetString() ?? "" : "";
                    var forceClean = payload.TryGetProperty("forceClean", out var fcProp) && fcProp.GetBoolean();
                    var interactive = payload.TryGetProperty("interactive", out var intProp) && intProp.GetBoolean();

                    if (!_appsById.TryGetValue(appId, out var app))
                    {
                        PostResponse(requestId, false, new { error = "未找到该应用" });
                        return;
                    }

                    if (!_activeUninstalls.TryAdd(appId, 0))
                    {
                        PostResponse(requestId, false, new { error = "该应用正在卸载中，请稍候" });
                        return;
                    }

                    PostResponse(requestId, true, new { started = true });

                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await _uninstallService.UninstallAsync(app, forceClean, interactive, evt =>
                            {
                                PostEvent(evt);
                                if (evt.Stage == "completed")
                                {
                                    _appsById.TryRemove(appId, out _);
                                }
                            });
                        }
                        finally
                        {
                            _activeUninstalls.TryRemove(appId, out _);
                        }
                    });
                    break;
                }

                case "folder.open":
                {
                    var path = payload.TryGetProperty("path", out var p) ? p.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
                    {
                        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
                    }
                    break;
                }

                case "snapshots.list":
                {
                    var snapshots = _snapshotService.GetSnapshots();
                    PostResponse(requestId, true, new { snapshots });
                    break;
                }

                case "snapshots.restore":
                {
                    var snapId = payload.TryGetProperty("snapshotId", out var sProp) ? sProp.GetString() ?? "" : "";
                    var (ok, message, snapshot) = await _snapshotService.RestoreSnapshotAsync(snapId);
                    PostResponse(requestId, ok, new { ok, message, error = ok ? null : message, snapshot });
                    break;
                }

                case "snapshots.clear":
                {
                    var clearedCount = await Task.Run(() => _snapshotService.ClearAllSnapshots());
                    PostResponse(requestId, true, new { clearedCount });
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            if (!string.IsNullOrWhiteSpace(requestId))
            {
                PostResponse(requestId, false, new { error = ex.Message });
            }
            PostEvent(new
            {
                type = "bridge.error",
                message = ex.Message
            });
        }
    }

    public void NotifyWindowState(bool maximized)
    {
        PostEvent(new
        {
            type = "window.state",
            maximized
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var cts = Interlocked.Exchange(ref _enrichCts, null);
        try { cts?.Cancel(); } catch { }
    }

    private async Task EnrichAppsInBackgroundAsync(List<InstalledApp> desktopApps, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        try
        {
            // 1. Parallel icon extraction for desktop apps that missed disk cache
            var iconsTask = Task.Run(() =>
            {
                var missingIcons = desktopApps.Where(a => string.IsNullOrEmpty(a.IconDataUrl)).ToList();
                if (missingIcons.Count == 0) return;

                var batch = new List<object>(16);
                var batchLock = new object();

                var parallelOpts = new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 6),
                    CancellationToken = ct
                };

                Parallel.ForEach(missingIcons, parallelOpts, app =>
                {
                    var icon = _appScanner.ExtractIconForApp(app);
                    if (string.IsNullOrEmpty(icon)) return;

                    app.IconDataUrl = icon;
                    List<object>? toFlush = null;
                    lock (batchLock)
                    {
                        batch.Add(new { id = app.Id, iconDataUrl = icon });
                        if (batch.Count >= 12)
                        {
                            toFlush = new List<object>(batch);
                            batch.Clear();
                        }
                    }

                    if (toFlush != null && !ct.IsCancellationRequested)
                    {
                        PostEvent(new { type = "apps.patch", patches = toFlush });
                    }
                });

                lock (batchLock)
                {
                    if (batch.Count > 0 && !ct.IsCancellationRequested)
                    {
                        PostEvent(new { type = "apps.patch", patches = new List<object>(batch) });
                        batch.Clear();
                    }
                }
            }, ct);

            // 2. Native WinRT Store apps scan (~50-150ms, no PowerShell!)
            var storeTask = Task.Run(() =>
            {
                var storeApps = _appScanner.ScanStoreFast(ct);
                if (storeApps.Count == 0 || ct.IsCancellationRequested) return storeApps;

                foreach (var app in storeApps)
                    _appsById[app.Id] = app;

                PostEvent(new { type = "apps.append", apps = storeApps });
                return storeApps;
            }, ct);

            await Task.WhenAll(iconsTask, storeTask);
            if (ct.IsCancellationRequested) return;

            // 3. Low-priority background directory size estimation for apps without EstimatedSize
            var allMissingSize = desktopApps
                .Concat(storeTask.Result)
                .Where(a => a.SizeBytes <= 0 && !string.IsNullOrWhiteSpace(a.InstallLocation))
                .ToList();

            if (allMissingSize.Count == 0) return;

            await Task.Run(() =>
            {
                var batch = new List<object>(12);
                var batchLock = new object();
                var opts = new ParallelOptions
                {
                    MaxDegreeOfParallelism = 2,
                    CancellationToken = ct
                };

                Parallel.ForEach(allMissingSize, opts, app =>
                {
                    var size = AppScannerService.EstimateDirectorySizeSafe(app.InstallLocation, ct);
                    if (size <= 0) return;

                    app.SizeBytes = size;
                    List<object>? toFlush = null;
                    lock (batchLock)
                    {
                        batch.Add(new { id = app.Id, sizeBytes = size });
                        if (batch.Count >= 8)
                        {
                            toFlush = new List<object>(batch);
                            batch.Clear();
                        }
                    }

                    if (toFlush != null && !ct.IsCancellationRequested)
                    {
                        PostEvent(new { type = "apps.patch", patches = toFlush });
                    }
                });

                lock (batchLock)
                {
                    if (batch.Count > 0 && !ct.IsCancellationRequested)
                    {
                        PostEvent(new { type = "apps.patch", patches = new List<object>(batch) });
                        batch.Clear();
                    }
                }
            }, ct);
        }
        catch (OperationCanceledException)
        {
            // Cancelled by a newer scan request
        }
        catch
        {
            // Background enrichment should never disrupt UI
        }
        finally
        {
            Interlocked.CompareExchange(ref _enrichCts, null, cts);
            try { cts.Dispose(); } catch { }
        }
    }

    private void PostResponse(string? requestId, bool ok, object data)
    {
        if (string.IsNullOrWhiteSpace(requestId)) return;
        PostJson(new
        {
            type = "response",
            requestId,
            ok,
            data
        });
    }

    private void PostEvent(object evt)
    {
        PostJson(evt);
    }

    private void PostJson(object payload)
    {
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        _window.Dispatcher.InvokeAsync(() =>
        {
            try
            {
                _webView.CoreWebView2?.PostWebMessageAsJson(json);
            }
            catch { }
        });
    }
}
