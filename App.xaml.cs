using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using Forms = System.Windows.Forms;

namespace GameSnap;

public partial class App : Application
{
    internal static readonly string[] QuickKeys = ["F6", "F7", "F8", "F9", "F10", "F11", "Ctrl + F10", "Ctrl + Shift + F12"];
    private const uint NoRepeat = 0x4000;
    private static readonly int[] HotKeyIds = [1, 2, 3];
    private Mutex? _instance;
    private EventWaitHandle? _showEvent;
    private RegisteredWaitHandle? _listener;
    private HwndSource? _messages;
    private Forms.NotifyIcon? _tray;
    private MainWindow? _window;
    private bool _quickAvailable;
    private bool _quickBusy;
    private bool _closing;
    private string _shortcutStatus = "";

    internal Settings Preferences { get; private set; } = null!;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args is ["--remove-own-startup"])
        {
            try { StartupRegistration.RemoveCurrentExecutable(); }
            catch (Exception error) { Settings.Log(error); Shutdown(1); return; }
            Shutdown();
            return;
        }
        bool trayOnly = e.Args.Contains("--tray");
        _instance = new Mutex(true, @"LocalGameSnap-Application", out bool first);
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"LocalGameSnap-Reopen");
        if (!first)
        {
            if (!trayOnly) _showEvent.Set();
            Shutdown();
            return;
        }
        Preferences = Settings.Load();
        _messages = new HwndSource(new HwndSourceParameters("GameSnap 使用快捷键") { ParentWindow = new nint(-3) });
        _messages.AddHook(HandleMessages);
        var icon = GetResourceStream(new Uri("pack://application:,,,/GameSnap.ico")).Stream;
        using (icon)
            _tray = new Forms.NotifyIcon { Icon = new System.Drawing.Icon(icon), Text = "GameSnap 截图", Visible = true };
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("打开 GameSnap", null, (_, _) => ShowApp());
        menu.Items.Add("打开截图相册", null, (_, _) => OpenAlbum());
        menu.Items.Add("开始或停止录制", null, (_, _) => OpenRecording());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("退出 GameSnap", null, (_, _) => ExitApp());
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => ShowApp();
        UpdateHotkeys();
        _listener = ThreadPool.RegisterWaitForSingleObject(_showEvent,
            (_, _) => Dispatcher.BeginInvoke(ShowApp), null, Timeout.Infinite, false);
        if (!trayOnly && !Preferences.StartInTray) ShowApp();
    }

    internal bool TrySetQuickKey(string key)
    {
        if (_messages is null || !QuickKeys.Contains(key)) return false;
        if (key == Preferences.QuickKey && _quickAvailable) return true;
        var old = Preferences.QuickKey;
        Native.UnregisterHotKey(_messages.Handle, 1);
        if (!_quickAvailable || old != key)
        {
            _quickAvailable = RegisterQuick(key);
            if (_quickAvailable)
            {
                Preferences.QuickKey = key;
                return true;
            }
            _quickAvailable = RegisterQuick(old);
        }
        return false;
    }

    private bool RegisterQuick(string hotkey)
    {
        if (!QuickKeys.Contains(hotkey)) return false;
        var parts = hotkey.Split(" + ");
        uint modifiers = NoRepeat;
        if (parts.Contains("Ctrl")) modifiers |= 2;
        if (parts.Contains("Shift")) modifiers |= 4;
        return Native.RegisterHotKey(_messages!.Handle, 1, modifiers, 0x6fU + uint.Parse(parts[^1][1..]));
    }

    private void UpdateHotkeys()
    {
        var unavailable = new List<string>();
        _quickAvailable = RegisterQuick(Preferences.QuickKey);
        if (!_quickAvailable) unavailable.Add(Preferences.QuickKey);
        if (!Native.RegisterHotKey(_messages!.Handle, 2, NoRepeat | 6, 0x79)) unavailable.Add("Ctrl + Shift + F10");
        if (!Native.RegisterHotKey(_messages.Handle, 3, NoRepeat | 6, 0x7A)) unavailable.Add("Ctrl + Shift + F11");
        _shortcutStatus = unavailable.Count > 0 ? $"快捷键不可用：{string.Join("、", unavailable)}。可在设置中更换快速截图键。" : "";
    }

    private nint HandleMessages(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg != 0x0312) return 0;
        handled = true;
        switch ((int)wParam)
        {
            case 1:
                var foreground = Native.GetForegroundWindow();
                _ = QuickCaptureAsync(foreground);
                break;
            case 2:
                if (_window?.IsSelecting != true) _ = GetWindow().StartSnipFromHotkey();
                break;
            case 3:
                OpenRecording();
                break;
        }
        return 0;
    }

    internal async Task QuickCaptureAsync(nint foreground)
    {
        if (_quickBusy || _window?.IsSelecting == true) return;
        _quickBusy = true;
        var monitor = Native.ActiveMonitor(foreground);
        var all = Preferences.AllMonitors;
        try
        {
            string output = Preferences.NewAlbumPath(".png");
            var result = await Task.Run(async () =>
            {
                var capture = all ? await Capture.DesktopAsync() : await Capture.DisplayAsync(monitor);
                if (foreground != 0 && foreground != Native.GetForegroundWindow())
                    throw new InvalidOperationException("截图期间前台窗口已切换，未保存当前画面。");
                Settings.WriteImage(capture.Image, output);
                return capture;
            });
            string clipboardStatus;
            try
            {
                await CopyQuickCaptureAsync(result.Image);
                clipboardStatus = "已复制到剪贴板";
            }
            catch (Exception error)
            {
                Settings.Log(error);
                clipboardStatus = "剪贴板复制失败";
            }
            _tray!.Text = $"GameSnap · 已保存 {result.Image.PixelWidth} × {result.Image.PixelHeight} · {clipboardStatus}";
            _window?.CaptureSaved(output, $"{result.Source}  ·  {clipboardStatus}");
        }
        catch (Exception error)
        {
            Settings.Log(error);
            _tray!.Text = "GameSnap · 截图失败，打开查看详情";
            _shortcutStatus = $"快速截图失败。{error.Message}";
            _window?.SetStatus(_shortcutStatus);
        }
        finally { _quickBusy = false; }
    }

    private async Task CopyQuickCaptureAsync(BitmapSource image)
    {
        const int ClipboardCannotOpen = unchecked((int)0x800401D0);
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                await Dispatcher.InvokeAsync(() => Clipboard.SetImage(image));
                return;
            }
            catch (ExternalException error) when (error.ErrorCode == ClipboardCannotOpen && attempt < 4)
            {
                await Task.Delay(40);
            }
        }
    }

    private MainWindow GetWindow()
    {
        if (_window is not null) return _window;
        _window = new MainWindow(Preferences);
        if (_shortcutStatus.Length > 0) _window.SetStatus(_shortcutStatus);
        return _window;
    }

    private void ShowApp()
    {
        if (_closing) return;
        var window = GetWindow();
        if (window.IsSelecting) return;
        window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    private void OpenRecording()
    {
        if (_closing || _window?.IsSelecting == true) return;
        var window = GetWindow();
        if (window.Recording) window.StopRecording();
        else _ = window.StartRecordingFromHotkey();
    }

    internal void OpenAlbum()
    {
        try
        {
            Directory.CreateDirectory(Preferences.Album);
            Settings.Open(Preferences.Album);
        }
        catch (Exception error) { GetWindow().Report(error); }
    }

    internal async void ExitApp()
    {
        if (_closing) return;
        _closing = true;
        if (_window is not null) await _window.FinishRecording();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _closing = true;
        _listener?.Unregister(null);
        _showEvent?.Dispose();
        if (_messages is not null)
        {
            foreach (int id in HotKeyIds) Native.UnregisterHotKey(_messages.Handle, id);
            _messages.Dispose();
        }
        if (_tray is not null)
        {
            _tray.Visible = false;
            _tray.ContextMenuStrip?.Dispose();
            _tray.Icon?.Dispose();
            _tray.Dispose();
        }
        _instance?.Dispose();
        base.OnExit(e);
    }

    internal bool IsExiting => _closing;
}
