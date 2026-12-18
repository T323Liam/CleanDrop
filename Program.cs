using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace CleanDrop;

internal static class Program
{
    private const string SingleInstanceMutexName = @"Local\CleanDrop.SingleInstance";
    private const string ActivateEventName = @"Local\CleanDrop.Activate";

    private static Mutex? _instanceMutex;
    private static EventWaitHandle? _activateEvent;
    private static readonly object ResolverLock = new();
    private static readonly Dictionary<string, Assembly> LoadedLibraries = new(StringComparer.OrdinalIgnoreCase);

    [STAThread]
    public static void Main()
    {
        bool createdNew;
        _instanceMutex = new Mutex(true, SingleInstanceMutexName, out createdNew);
        if (!createdNew)
        {
            SignalExistingInstance();
            _instanceMutex.Dispose();
            return;
        }

        try
        {
            RegisterAssemblyResolver();
            PrepareWebView2Loader();

            _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
            var activationThread = new Thread(ActivationLoop)
            {
                IsBackground = true,
                Name = "CleanDrop.Activation"
            };
            activationThread.Start();

            var app = new App();
            app.InitializeComponent();
            app.Run();
        }
        finally
        {
            _activateEvent?.Dispose();
            try { _instanceMutex.ReleaseMutex(); } catch { }
            _instanceMutex.Dispose();
        }
    }

    private static void RegisterAssemblyResolver()
    {
        var asm = Assembly.GetExecutingAssembly();
        var resourceMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in asm.GetManifestResourceNames())
        {
            if (name.StartsWith("lib/", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                var simpleName = Path.GetFileNameWithoutExtension(name.Substring(4));
                resourceMap[simpleName] = name;
            }
        }

        AppDomain.CurrentDomain.AssemblyResolve += (_, args) =>
        {
            var requested = new AssemblyName(args.Name).Name;
            if (string.IsNullOrEmpty(requested) || !resourceMap.TryGetValue(requested, out var resourceName))
                return null;

            lock (ResolverLock)
            {
                if (LoadedLibraries.TryGetValue(requested, out var loaded))
                    return loaded;

                using var stream = asm.GetManifestResourceStream(resourceName);
                if (stream == null) return null;
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                var assembly = Assembly.Load(ms.ToArray());
                LoadedLibraries[requested] = assembly;
                return assembly;
            }
        };
    }

    private static void PrepareWebView2Loader()
    {
        var asm = Assembly.GetExecutingAssembly();
        string? resourceName = null;
        foreach (var name in asm.GetManifestResourceNames())
        {
            if (name.Equals("lib/WebView2Loader.dll", StringComparison.OrdinalIgnoreCase))
            {
                resourceName = name;
                break;
            }
        }
        if (resourceName == null) return;

        byte[] bytes;
        using (var stream = asm.GetManifestResourceStream(resourceName))
        {
            if (stream == null) return;
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            bytes = ms.ToArray();
        }

        var hash = bytes.HashHex(16);
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CleanDrop", "bin", hash);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "WebView2Loader.dll");

        if (!FileMatchesBytes(path, bytes))
        {
            var tmp = path + "." + Process.GetCurrentProcess().Id + ".tmp";
            try
            {
                File.WriteAllBytes(tmp, bytes);
                try
                {
                    if (File.Exists(path)) File.Delete(path);
                    File.Move(tmp, path);
                }
                catch
                {
                    // Clean up leaked tmp if another process holds the target
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                }
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }

        // Only load the native DLL if on-disk bytes strictly match the embedded payload
        if (!FileMatchesBytes(path, bytes))
        {
            try
            {
                var fallbackDir = Path.Combine(Path.GetTempPath(), "CleanDrop", hash + "_" + Process.GetCurrentProcess().Id);
                Directory.CreateDirectory(fallbackDir);
                var fallbackPath = Path.Combine(fallbackDir, "WebView2Loader.dll");
                File.WriteAllBytes(fallbackPath, bytes);
                if (FileMatchesBytes(fallbackPath, bytes))
                {
                    SetDllDirectory(fallbackDir);
                    LoadLibrary(fallbackPath);
                }
            }
            catch { }
            return;
        }

        try
        {
            SetDllDirectory(dir);
            LoadLibrary(path);
        }
        catch { }
    }

    private static bool FileMatchesBytes(string path, byte[] expected)
    {
        try
        {
            if (!File.Exists(path)) return false;
            var existing = File.ReadAllBytes(path);
            if (existing.Length != expected.Length) return false;
            for (var i = 0; i < expected.Length; i++)
            {
                if (existing[i] != expected[i]) return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void SignalExistingInstance()
    {
        try { AllowSetForegroundWindow(ASFW_ANY); } catch { }

        for (var attempt = 0; attempt < 50; attempt++)
        {
            if (TrySignalOnce()) return;
            Thread.Sleep(100);
        }
    }

    private static bool TrySignalOnce()
    {
        try
        {
            using var ev = EventWaitHandle.OpenExisting(ActivateEventName);
            ev.Set();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void ActivationLoop()
    {
        while (true)
        {
            try
            {
                if (!_activateEvent!.WaitOne()) continue;

                for (var attempt = 0; attempt < 300; attempt++)
                {
                    var app = Application.Current;
                    if (app != null)
                    {
                        app.Dispatcher.BeginInvoke(new Action(() => ActivateWhenReady(app, 0)));
                        break;
                    }
                    Thread.Sleep(50);
                }
            }
            catch
            {
                return;
            }
        }
    }

    private static void ActivateWhenReady(Application app, int attempt)
    {
        if (app.MainWindow is Window window && window.IsLoaded)
        {
            ActivateWindow(window);
            return;
        }

        if (attempt >= 100) return;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            ActivateWhenReady(app, attempt + 1);
        };
        timer.Start();
    }

    private static void ActivateWindow(Window window)
    {
        var wasMinimized = window.WindowState == WindowState.Minimized;
        if (wasMinimized)
            window.WindowState = WindowState.Normal;

        window.Show();
        window.Activate();

        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        if (wasMinimized || IsIconic(hwnd))
            ShowWindow(hwnd, SW_RESTORE);
        ForceForegroundWindow(hwnd);
    }

    private static void ForceForegroundWindow(IntPtr hwnd)
    {
        if (GetForegroundWindow() == hwnd) return;

        var currentThread = GetCurrentThreadId();
        var foregroundWindow = GetForegroundWindow();
        var foregroundThread = foregroundWindow == IntPtr.Zero
            ? 0
            : GetWindowThreadProcessId(foregroundWindow, out _);

        var attached = foregroundThread != 0 &&
                       foregroundThread != currentThread &&
                       AttachThreadInput(currentThread, foregroundThread, true);
        try
        {
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
            SetFocus(hwnd);
        }
        finally
        {
            if (attached)
                AttachThreadInput(currentThread, foregroundThread, false);
        }

        if (GetForegroundWindow() != hwnd)
        {
            // Last resort: briefly make the window topmost so it cannot stay buried behind other apps
            SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
            SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
            SetForegroundWindow(hwnd);
        }
    }

    private const int ASFW_ANY = -1;
    private const int SW_RESTORE = 9;
    private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    private static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_SHOWWINDOW = 0x0040;

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int dwProcessId);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetDllDirectory(string lpPathName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibrary(string lpFileName);
}
