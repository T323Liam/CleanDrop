using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using CleanDrop.Models;
using CleanDrop.Services;
using Microsoft.Web.WebView2.Wpf;

namespace CleanDrop.Bridge;

public class WebMessageBridge
{
    private readonly WebView2 _webView;
    private readonly Window _window;
    private readonly Action<bool> _onThemeChanged;
    private readonly AppScannerService _appScanner;
    private readonly LeftoverScannerService _leftoverScanner;
    private readonly SnapshotService _snapshotService;
    private readonly UninstallService _uninstallService;
    private readonly ConcurrentDictionary<string, InstalledApp> _appsById = new();
    private Task<List<InstalledApp>>? _initialScanTask;
    private CancellationTokenSource? _enrichCts;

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
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            var action = root.TryGetProperty("action", out var actProp) ? actProp.GetString() : null;
            var requestId = root.TryGetProperty("requestId", out var reqProp) ? reqProp.GetString() : null;
            var payload = root.TryGetProperty("payload", out var payProp) ? payProp : default;

            if (string.IsNullOrWhiteSpace(action)) return;

            switch (action)
            {
                case "ui.ready":
                    _window.Dispatcher.Invoke(() =>
                    {
                        if (_window is MainWindow mw)
                            mw.RevealWebView();
                    });
                    break;

                case "window.minimize":
                    _window.Dispatcher.Invoke(() => _window.WindowState = WindowState.Minimized);
                    break;

                case "window.maximize":
                    _window.Dispatcher.Invoke(() =>
                    {
                        _window.WindowState = _window.WindowState == WindowState.Maximized
                            ? WindowState.Normal
                            : WindowState.Maximized;
                    });
                    PostResponse(requestId, true, new { maximized = _window.WindowState == WindowState.Maximized });
                    break;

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
                    // Cancel any previous background enrichment pass
                    var newCts = new CancellationTokenSource();
                    var prevCts = Interlocked.Exchange(ref _enrichCts, newCts);
                    try { prevCts?.Cancel(); prevCts?.Dispose(); } catch { }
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
                    _ = EnrichAppsInBackgroundAsync(apps, ct);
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

                    PostResponse(requestId, true, new { started = true });

                    _ = Task.Run(async () =>
                    {
                        await _uninstallService.UninstallAsync(app, forceClean, interactive, evt =>
                        {
                            PostEvent(evt);
                            if (evt.Stage == "completed")
                            {
                                _appsById.TryRemove(appId, out _);
                            }
                        });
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
                    PostResponse(requestId, ok, new { ok, message, snapshot });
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
            PostEvent(new
            {
                type = "bridge.error",
                message = ex.Message
            });
        }
    }

    private async Task EnrichAppsInBackgroundAsync(List<InstalledApp> desktopApps, CancellationToken ct)
    {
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
