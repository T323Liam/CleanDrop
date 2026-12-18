using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using CleanDrop.Bridge;
using CleanDrop.Models;
using CleanDrop.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace CleanDrop;

public partial class MainWindow : Window
{
    private WebMessageBridge? _bridge;
    private bool _webViewRevealed;
    private readonly AppScannerService _appScanner;
    private readonly Task<List<InstalledApp>> _initialScanTask;
    private readonly Task<CoreWebView2Environment> _webViewEnvTask;

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMWCP_ROUND = 2;
    private const int DWMSBT_MAINWINDOW = 2; // Mica

    private const int GWL_STYLE = -16;
    private const int WS_SYSMENU = 0x00080000;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const uint WM_NCLBUTTONDOWN = 0x00A1;
    private const int HTCAPTION = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    public void StartNativeDrag()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        ReleaseCapture();
        SendMessage(hwnd, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
    }

    public void StartNativeResize(int hitTest)
    {
        // Only allow standard HTLEFT(10)..HTBOTTOMRIGHT(17) resize directions when not maximized
        if (WindowState == WindowState.Maximized) return;
        if (hitTest < 10 || hitTest > 17) return;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        ReleaseCapture();
        SendMessage(hwnd, WM_NCLBUTTONDOWN, (IntPtr)hitTest, IntPtr.Zero);
    }

    public void RevealWebView()
    {
        if (_webViewRevealed) return;
        _webViewRevealed = true;
        WebView.Visibility = Visibility.Visible;
        SplashLayer.Visibility = Visibility.Collapsed;
    }

    public MainWindow()
    {
        // Pre-warm WebView2 environment in parallel with WPF InitializeComponent & window creation
        var userDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CleanDrop", "WebView2");
        Directory.CreateDirectory(userDataDir);
        var envOpts = new CoreWebView2EnvironmentOptions("--no-proxy-server");
        _webViewEnvTask = CoreWebView2Environment.CreateAsync(null, userDataDir, envOpts);

        // Start ultra-fast registry scan immediately in parallel (~15-100ms)
        _appScanner = new AppScannerService(new IconExtractorService());
        _initialScanTask = Task.Run(() => _appScanner.ScanDesktopFast());

        InitializeComponent();
        ApplySplashTheme(IsSystemDarkTheme());
        StateChanged += MainWindow_StateChanged;
        Closed += (_, _) => _bridge?.Dispose();
    }

    private static bool IsSystemDarkTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int val)
                return val == 0;
        }
        catch { }
        return false;
    }

    private void ApplySplashTheme(bool isDark)
    {
        SplashTitle.Foreground = new SolidColorBrush(
            isDark ? Color.FromRgb(0xF1, 0xF5, 0xF9) : Color.FromRgb(0x0F, 0x17, 0x2A));
        SplashSubtitle.Foreground = new SolidColorBrush(
            isDark ? Color.FromRgb(0x94, 0xA3, 0xB8) : Color.FromRgb(0x64, 0x74, 0x8B));
        SplashTrack.Background = new SolidColorBrush(
            isDark ? Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x14, 0x0F, 0x17, 0x2A));
    }

    private void RootGrid_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_webViewRevealed && e.ButtonState == MouseButtonState.Pressed)
        {
            StartNativeDrag();
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        var helper = new WindowInteropHelper(this);
        var source = HwndSource.FromHwnd(helper.Handle);
        if (source?.CompositionTarget != null)
        {
            source.CompositionTarget.BackgroundColor = Colors.Transparent;
        }

        // Remove WS_SYSMENU so DWM does not paint native min/max/close buttons behind WebView2
        int style = GetWindowLong(helper.Handle, GWL_STYLE);
        SetWindowLong(helper.Handle, GWL_STYLE, style & ~WS_SYSMENU);
        SetWindowPos(helper.Handle, IntPtr.Zero, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);

        ApplyWin11Backdrop(helper.Handle, isDark: IsSystemDarkTheme());
    }

    private void ApplyWin11Backdrop(IntPtr hwnd, bool isDark)
    {
        ApplySplashTheme(isDark);
        RootGrid.Background = new SolidColorBrush(
            isDark
                ? Color.FromArgb(0xAD, 0x16, 0x18, 0x1D)
                : Color.FromArgb(0xB8, 0xF6, 0xF8, 0xFC));

        if (hwnd == IntPtr.Zero) return;

        try
        {
            int darkVal = isDark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkVal, sizeof(int));

            int cornerVal = DWMWCP_ROUND;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerVal, sizeof(int));

            int backdropVal = DWMSBT_MAINWINDOW;
            DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdropVal, sizeof(int));
        }
        catch { }
    }

    private void MainWindow_StateChanged(object? sender, EventArgs e)
    {
        bool maximized = WindowState == WindowState.Maximized;
        if (maximized)
        {
            Padding = new Thickness(7);
            WebView.Margin = new Thickness(0);
        }
        else
        {
            Padding = new Thickness(0);
            WebView.Margin = new Thickness(5);
        }
        _bridge?.NotifyWindowState(maximized);
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var env = await _webViewEnvTask;
            await WebView.EnsureCoreWebView2Async(env);
            WebView.DefaultBackgroundColor = System.Drawing.Color.Transparent;

            WebView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            WebView.CoreWebView2.Settings.IsStatusBarEnabled = false;
            WebView.CoreWebView2.Settings.IsZoomControlEnabled = false;

            WebView.CoreWebView2.NavigationCompleted += async (_, _) =>
            {
                try
                {
                    // Safety fallback if ui.ready somehow never arrives
                    await Task.Delay(2500);
                    if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished && !_webViewRevealed)
                    {
                        Dispatcher.Invoke(RevealWebView);
                    }
                }
                catch { }
            };

            _bridge = new WebMessageBridge(WebView, this, _appScanner, _initialScanTask, isDark =>
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                ApplyWin11Backdrop(hwnd, isDark);
            });

            WebView.CoreWebView2.WebMessageReceived += async (_, args) =>
            {
                await _bridge.HandleMessageAsync(args.WebMessageAsJson);
            };

#if DEBUG
            var devUrl = Environment.GetEnvironmentVariable("CLEANDROP_DEV_URL");
            if (!string.IsNullOrWhiteSpace(devUrl) &&
                Uri.TryCreate(devUrl, UriKind.Absolute, out var devUri) &&
                (devUri.Scheme == Uri.UriSchemeHttp || devUri.Scheme == Uri.UriSchemeHttps) &&
                devUri.IsLoopback)
            {
                WebView.CoreWebView2.Navigate(devUri.ToString());
                return;
            }
#endif
            {
                var wwwroot = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wwwroot");
                if (Directory.Exists(wwwroot))
                {
                    // Avoid ".local" (mDNS lookup adds a ~2s timeout on Windows); use ".example" per WebView2 docs
                    WebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                        "cleandrop.example",
                        wwwroot,
                        CoreWebView2HostResourceAccessKind.Allow);
                }
                else
                {
                    // Single-file mode: serve embedded wwwroot assets directly from memory (zero disk I/O)
                    var asm = Assembly.GetExecutingAssembly();
                    var resourceMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var name in asm.GetManifestResourceNames())
                    {
                        var normalized = name.Replace('\\', '/');
                        if (normalized.StartsWith("wwwroot/", StringComparison.OrdinalIgnoreCase))
                        {
                            var relPath = normalized["wwwroot/".Length..];
                            resourceMap[relPath] = name;
                        }
                    }

                    WebView.CoreWebView2.AddWebResourceRequestedFilter(
                        "https://cleandrop.example/*",
                        CoreWebView2WebResourceContext.All);

                    WebView.CoreWebView2.WebResourceRequested += (_, args) =>
                    {
                        if (!Uri.TryCreate(args.Request.Uri, UriKind.Absolute, out var uri)) return;
                        var rel = uri.AbsolutePath.TrimStart('/');
                        if (string.IsNullOrEmpty(rel)) rel = "index.html";

                        if (!resourceMap.TryGetValue(rel, out var resName)) return;
                        var stream = asm.GetManifestResourceStream(resName);
                        if (stream == null) return;

                        var contentType = GetContentType(rel);
                        var cacheControl = rel.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
                            ? "no-store"
                            : "public, max-age=31536000, immutable";
                        args.Response = WebView.CoreWebView2.Environment.CreateWebResourceResponse(
                            stream, 200, "OK", $"Content-Type: {contentType}\r\nCache-Control: {cacheControl}");
                    };
                }

                WebView.CoreWebView2.Navigate("https://cleandrop.example/index.html");
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"初始化界面引擎失败：{ex.Message}", "CleanDrop", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static string GetContentType(string path) =>
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".html" or ".htm" => "text/html; charset=utf-8",
            ".js" or ".mjs" => "application/javascript; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".svg" => "image/svg+xml",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".ico" => "image/x-icon",
            ".json" => "application/json; charset=utf-8",
            ".woff2" => "font/woff2",
            ".woff" => "font/woff",
            _ => "application/octet-stream"
        };
}
