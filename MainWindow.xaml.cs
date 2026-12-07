using System.Globalization;
using System.Windows.Interop;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace GameSnap;

public partial class MainWindow : Window
{
    private readonly Settings _settings;
    private Recorder? _recorder;
    private Task? _recordTask;
    private bool _ready;
    private bool _snipping;
    private CaptureMode _lastSnipMode = CaptureMode.Rectangle;
    private int _albumRefresh;
    private string? _currentAlbumPath;

    internal bool IsSelecting => _snipping;
    internal bool Recording => _recorder is not null;
    private App OwnerApp => (App)Application.Current;

    internal MainWindow(Settings settings)
    {
        _settings = settings;
        InitializeComponent();
        QuickKeyChoice.ItemsSource = App.QuickKeys;
        QuickKeyChoice.SelectedItem = settings.QuickKey;
        AllMonitorsSetting.IsChecked = settings.AllMonitors;
        StartInTraySetting.IsChecked = settings.StartInTray;
        SaveSnipsSetting.IsChecked = settings.SaveSnips;
        CopySnipsSetting.IsChecked = settings.CopySnips;
        DesktopSetting.IsChecked = settings.DesktopAudio;
        MicrophoneSetting.IsChecked = settings.Microphone;
        SourceInitialized += (_, _) =>
        {
            int dark = 1;
            Native.DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref dark, sizeof(int));
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) Dispatcher.BeginInvoke(() => _ = RefreshVisibleFiles());
            else
            {
                RecentFiles.Children.Clear();
                AlbumFiles.Children.Clear();
            }
        };
        Closing += (_, args) =>
        {
            if (OwnerApp.IsExiting) return;
            args.Cancel = true;
            Hide();
        };
        ImageEditor.Changed += () =>
        {
            if (ImageEditor.Image is { } image) SetStatus($"{image.PixelWidth} × {image.PixelHeight} 像素");
        };
        _ready = true;
        RefreshSettingsLabels();
        ShowPage(HomePage);
        SelectTool(EditTool.Pen);
    }

    private void ShowPage(FrameworkElement page)
    {
        foreach (var view in new FrameworkElement[] { HomePage, AlbumPage, SettingsPage, EditorPage })
            view.Visibility = view == page ? Visibility.Visible : Visibility.Collapsed;
        foreach (var button in new[] { HomeNav, AlbumNav, SettingsNav })
            button.Background = Brushes.Transparent;
        var selected = page == HomePage ? HomeNav : page == AlbumPage ? AlbumNav : page == SettingsPage ? SettingsNav : null;
        if (selected is not null) selected.Background = (Brush)FindResource("Surface");
        if (IsVisible) _ = RefreshVisibleFiles();
    }

    private void Home_Click(object sender, RoutedEventArgs e) => ShowPage(HomePage);
    private void Album_Click(object sender, RoutedEventArgs e) => ShowPage(AlbumPage);
    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        ShowPage(SettingsPage);
        try { RunAtLoginSetting.IsChecked = StartupRegistration.IsEnabled(); }
        catch (Exception error) { Report(error); }
    }
    private void Hide_Click(object sender, RoutedEventArgs e) => Hide();
    private void OpenAlbum_Click(object sender, RoutedEventArgs e) => OwnerApp.OpenAlbum();
    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = RefreshVisibleFiles();

    internal void SetStatus(string message)
    {
        StatusText.Text = message;
        StatusText.ToolTip = message;
    }

    internal void Report(Exception error)
    {
        Settings.Log(error);
        SetStatus(error.Message);
    }

    internal void CaptureSaved(string path, string details)
    {
        SetStatus($"已保存  ·  {Path.GetFileName(path)}  ·  {details}");
        if (IsVisible) _ = RefreshVisibleFiles();
    }

    private static CaptureMode SelectedMode(ComboBox control) =>
        Enum.Parse<CaptureMode>((string)((ComboBoxItem)control.SelectedItem).Tag);

    private async void Capture_Click(object sender, RoutedEventArgs e) =>
        await BeginCapture(SelectedMode(ModeChoice), int.Parse((string)((ComboBoxItem)DelayChoice.SelectedItem).Tag), false);

    private async void Record_Click(object sender, RoutedEventArgs e)
    {
        if (Recording) StopRecording();
        else await BeginCapture(CaptureMode.Recording, 0, false);
    }

    internal Task StartSnipFromHotkey() => BeginCapture(_lastSnipMode, 0, true);
    internal Task StartRecordingFromHotkey() => BeginCapture(CaptureMode.Recording, 0, true);

    private async Task BeginCapture(CaptureMode mode, int delay, bool fromHotkey)
    {
        if (_snipping || (Recording && mode == CaptureMode.Recording)) return;
        _snipping = true;
        bool showAgain = IsVisible && !fromHotkey;
        Hide();
        async Task FinishSnip(BitmapSource image)
        {
            showAgain = false;
            await CompleteSnip(image);
        }
        try
        {
            if (delay > 0) await Task.Delay(TimeSpan.FromSeconds(delay));
            var desktop = await Task.Run(async () =>
            {
                Native.DwmFlush();
                return await Capture.DesktopAsync();
            });
            if (mode == CaptureMode.Fullscreen)
            {
                await FinishSnip(desktop.Image);
                return;
            }
            var selection = Selection.Pick(desktop, mode, out var pickedMode);
            mode = pickedMode;
            if (mode is CaptureMode.Rectangle or CaptureMode.Freeform or CaptureMode.Window) _lastSnipMode = mode;
            if (selection is null) return;
            if (mode == CaptureMode.Fullscreen)
            {
                await FinishSnip(desktop.Image);
                return;
            }
            if (mode == CaptureMode.Recording)
            {
                var local = Selection.PixelBounds(selection.Region!.Bounds, desktop.Image);
                var area = new Native.Rect(desktop.Bounds.Left + local.X, desktop.Bounds.Top + local.Y,
                    desktop.Bounds.Left + local.X + local.Width, desktop.Bounds.Top + local.Y + local.Height);
                var best = Native.Displays().Select(screen => (Screen: screen, Area: screen.Bounds.Intersect(area)))
                    .Where(option => option.Area.Width > 0 && option.Area.Height > 0)
                    .OrderByDescending(option => (long)option.Area.Width * option.Area.Height).FirstOrDefault();
                if (best.Screen is null || area != best.Area)
                    throw new InvalidOperationException("请在同一台显示器内框选录制区域。");
                _recorder = new Recorder(best.Screen, area, _settings);
                showAgain = false;
                RecordButton.Content = "停止录制";
                SetStatus("正在录制  ·  按 Ctrl + Shift + F11 停止");
                _recordTask = RunRecording(_recorder);
                return;
            }
            if (mode == CaptureMode.Color)
            {
                int x = Math.Clamp(selection.ScreenPoint.X - desktop.Bounds.Left, 0, desktop.Image.PixelWidth - 1);
                int y = Math.Clamp(selection.ScreenPoint.Y - desktop.Bounds.Top, 0, desktop.Image.PixelHeight - 1);
                var pixel = new byte[4];
                new FormatConvertedBitmap(desktop.Image, PixelFormats.Bgr32, null, 0)
                    .CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
                string color = $"#{pixel[2]:X2}{pixel[1]:X2}{pixel[0]:X2}";
                Clipboard.SetText(color);
                SetStatus($"已复制色值 {color}");
                return;
            }
            if (mode == CaptureMode.Window)
            {
                var image = await Task.Run(async () =>
                {
                    Native.DwmFlush();
                    return await WinCapture.SnapshotAsync(selection.SelectedWindow, true);
                });
                await FinishSnip(image);
                return;
            }
            await FinishSnip(Selection.Extract(desktop.Image, selection.Region!, mode));
        }
        catch (Exception error)
        {
            Report(error);
            Show();
            Activate();
        }
        finally
        {
            _snipping = false;
            if (showAgain && !IsVisible) Show();
        }
    }

    private async Task CompleteSnip(BitmapSource image)
    {
        string? path = null;
        if (_settings.SaveSnips)
        {
            try
            {
                string target = _settings.NewAlbumPath(".png");
                await Task.Run(() => Settings.WriteImage(image, target));
                path = target;
            }
            catch (Exception error) { Settings.Log(error); }
        }
        SetEditorImage(image, path);
        if (_settings.CopySnips)
        {
            try { Clipboard.SetImage(image); }
            catch (Exception error) { Report(error); }
        }
        if (_settings.SaveSnips && path is null) SetStatus("截图已打开。自动保存失败，可使用“另存为”。");
    }

    private async Task RunRecording(Recorder recorder)
    {
        try
        {
            string path = await Task.Run(async () =>
            {
                Native.DwmFlush();
                return await recorder.RecordAsync();
            });
            if (!OwnerApp.IsExiting)
            {
                Show();
                ShowPage(AlbumPage);
                CaptureSaved(path, "MP4");
            }
        }
        catch (Exception error)
        {
            Report(error);
            if (!OwnerApp.IsExiting) Show();
        }
        finally
        {
            _recorder = null;
            RecordButton.Content = "开始录制";
        }
    }

    internal void StopRecording()
    {
        _recorder?.Stop();
        SetStatus("正在完成录制文件…");
    }

    internal async Task FinishRecording()
    {
        if (!Recording) return;
        StopRecording();
        if (_recordTask is not null) await _recordTask;
    }

    private void RefreshSettingsLabels()
    {
        HeroShortcut.Content = _settings.QuickKey;
        QuickDestination.Text = _settings.Album;
        QuickDestination.ToolTip = _settings.Album;
        SettingsDestination.Text = _settings.Album;
        SettingsDestination.ToolTip = _settings.Album;
    }

    private void QuickKey_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || QuickKeyChoice.SelectedItem is not string choice) return;
        if (!OwnerApp.TrySetQuickKey(choice))
        {
            _ready = false;
            QuickKeyChoice.SelectedItem = _settings.QuickKey;
            _ready = true;
            SetStatus($"{choice} 已被其他程序使用，请选择其他按键。");
            return;
        }
        SaveSettings();
    }

    private void Options_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _settings.AllMonitors = AllMonitorsSetting.IsChecked == true;
        _settings.StartInTray = StartInTraySetting.IsChecked == true;
        _settings.SaveSnips = SaveSnipsSetting.IsChecked == true;
        _settings.CopySnips = CopySnipsSetting.IsChecked == true;
        _settings.DesktopAudio = DesktopSetting.IsChecked == true;
        _settings.Microphone = MicrophoneSetting.IsChecked == true;
        SaveSettings();
    }

    private void RunAtLogin_Click(object sender, RoutedEventArgs e)
    {
        bool enabled = RunAtLoginSetting.IsChecked == true;
        try
        {
            StartupRegistration.SetEnabled(enabled);
            SetStatus(enabled ? "已开启登录 Windows 后自动启动" : "已关闭登录 Windows 后自动启动");
        }
        catch (Exception error)
        {
            RunAtLoginSetting.IsChecked = !enabled;
            Report(error);
        }
    }

    private void ChangeAlbum_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择 GameSnap 相册", InitialDirectory = _settings.Album };
        if (dialog.ShowDialog(this) != true) return;
        _settings.Album = dialog.FolderName;
        SaveSettings();
    }

    private void SaveSettings()
    {
        try { _settings.Save(); RefreshSettingsLabels(); SetStatus("设置已保存"); }
        catch (Exception error) { Report(error); }
    }

    private async Task RefreshVisibleFiles()
    {
        var page = HomePage.IsVisible ? RecentFiles : AlbumPage.IsVisible ? AlbumFiles : null;
        if (page is null) return;
        int refresh = ++_albumRefresh;
        string folder = _settings.Album;
        try
        {
            var files = await Task.Run(() => LoadFiles(folder, page == RecentFiles ? 4 : 100));
            if (refresh != _albumRefresh || !page.IsVisible) return;
            page.Children.Clear();
            if (files.Length == 0)
            {
                page.Children.Add(new TextBlock
                {
                    Text = "相册还没有截图或录制。",
                    Foreground = (Brush)FindResource("Muted"),
                    Margin = new Thickness(0, 6, 0, 0)
                });
            }
            foreach (var file in files) page.Children.Add(CreateFileCard(file.Path, file.Thumbnail, file.Time));
        }
        catch (Exception error) { Report(error); }
    }

    private static (string Path, BitmapSource? Thumbnail, DateTime Time)[] LoadFiles(string folder, int limit)
    {
        if (!Directory.Exists(folder)) return [];
        return new DirectoryInfo(folder).EnumerateFiles()
            .Where(file => file.Extension.ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".mp4")
            .OrderByDescending(file => file.LastWriteTime).Take(limit)
            .Select(file =>
            {
                BitmapSource? image = null;
                if (!file.Extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase))
                {
                    try { image = Settings.ReadImage(file.FullName, 256); }
                    catch (Exception error) when (error is IOException or FormatException or NotSupportedException or ArgumentException) { }
                }
                return (file.FullName, image, file.LastWriteTime);
            }).ToArray();
    }

    private Button CreateFileCard(string path, BitmapSource? thumbnail, DateTime date)
    {
        var tile = new StackPanel { Width = 148 };
        var display = new Border { Height = 78, Background = (Brush)FindResource("Background"), CornerRadius = new CornerRadius(5), ClipToBounds = true };
        display.Child = thumbnail is null
            ? new TextBlock { Text = Path.GetExtension(path).Equals(".mp4", StringComparison.OrdinalIgnoreCase) ? "▶  MP4" : "预览不可用",
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            : new Image { Source = thumbnail, Stretch = Stretch.Uniform };
        tile.Children.Add(display);
        tile.Children.Add(new TextBlock { Text = $"{date:MM-dd HH:mm:ss}  ·  {Path.GetExtension(path)[1..].ToUpperInvariant()}", Margin = new Thickness(0, 6, 0, 0), FontSize = 12 });
        var button = new Button { Content = tile, ToolTip = Path.GetFileName(path), Margin = new Thickness(0, 0, 9, 9) };
        button.Click += (_, _) => OpenFile(path, true);
        return button;
    }

    private void OpenImage_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "打开截图", Filter = "图像|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.webp|所有文件|*.*" };
        if (dialog.ShowDialog(this) == true) OpenFile(dialog.FileName, false);
    }

    private void OpenFile(string path, bool inAlbum)
    {
        try
        {
            if (Path.GetExtension(path).Equals(".mp4", StringComparison.OrdinalIgnoreCase)) Settings.Open(path);
            else ShowImage(Settings.ReadImage(path), inAlbum ? path : null);
        }
        catch (Exception error) { Report(error); }
    }

    private void ShowImage(BitmapSource image, string? albumPath)
    {
        SetEditorImage(image, albumPath);
        if (!IsVisible) Show();
        Activate();
    }

    private void SetEditorImage(BitmapSource image, string? albumPath)
    {
        _currentAlbumPath = albumPath;
        ImageEditor.SetImage(image);
        ZoomChoice.SelectedIndex = 1;
        ShowPage(EditorPage);
    }

    private void Tool_Click(object sender, RoutedEventArgs e) => SelectTool(Enum.Parse<EditTool>((string)((Button)sender).Tag));

    private void SelectTool(EditTool tool)
    {
        ImageEditor.Tool = tool;
        foreach (var button in EditToolbar.Children.OfType<Button>().Where(button => button.Tag is string))
        {
            bool selected = (string)button.Tag == tool.ToString();
            button.BorderBrush = (Brush)FindResource(selected ? "Accent" : "Stroke");
        }
    }

    private void InkColor_Click(object sender, RoutedEventArgs e)
    {
        var ink = ImageEditor.Ink;
        using var dialog = new Forms.ColorDialog { Color = System.Drawing.Color.FromArgb(ink.R, ink.G, ink.B), FullOpen = true };
        if (dialog.ShowDialog() != Forms.DialogResult.OK) return;
        ImageEditor.Ink = Color.FromRgb(dialog.Color.R, dialog.Color.G, dialog.Color.B);
        ColorButton.BorderBrush = new SolidColorBrush(ImageEditor.Ink);
    }

    private void Width_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (ImageEditor is not null) ImageEditor.StrokeWidth = double.Parse((string)((ComboBoxItem)WidthChoice.SelectedItem).Tag, CultureInfo.InvariantCulture);
    }

    private void Emoji_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (ImageEditor is not null) ImageEditor.Emoji = (string)((ComboBoxItem)EmojiChoice.SelectedItem).Content;
    }

    private void Zoom_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (ImageEditor is not null) ImageEditor.SetZoom(double.Parse((string)((ComboBoxItem)ZoomChoice.SelectedItem).Tag, CultureInfo.InvariantCulture));
    }

    private void Undo_Click(object sender, RoutedEventArgs e) => ImageEditor.Undo();
    private void Redo_Click(object sender, RoutedEventArgs e) => ImageEditor.Redo();
    private void Rotate_Click(object sender, RoutedEventArgs e) => ImageEditor.Rotate();
    private void Copy_Click(object sender, RoutedEventArgs e) => Guard(() =>
    {
        Clipboard.SetImage(ImageEditor.Flatten());
        SetStatus("已复制截图到剪贴板");
    });

    private async void Save_Click(object sender, RoutedEventArgs e) => await SaveImage(null);
    private async void SaveAs_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "另存为", FileName = "GameSnap.png", DefaultExt = ".png",
            Filter = "PNG 图像|*.png|JPEG 图像|*.jpg|位图|*.bmp|GIF 图像|*.gif"
        };
        if (dialog.ShowDialog(this) == true) await SaveImage(dialog.FileName);
    }

    private async Task SaveImage(string? output)
    {
        try
        {
            bool saveToAlbum = output is null;
            var path = output ?? _currentAlbumPath ?? _settings.NewAlbumPath(".png");
            var image = ImageEditor.Flatten();
            await Task.Run(() => Settings.WriteImage(image, path));
            if (saveToAlbum) _currentAlbumPath = path;
            SetStatus($"已保存  ·  {Path.GetFileName(path)}");
        }
        catch (Exception error) { Report(error); }
    }

    private void Print_Click(object sender, RoutedEventArgs e) => Guard(() =>
    {
        var dialog = new PrintDialog();
        if (dialog.ShowDialog() != true) return;
        var image = ImageEditor.Flatten();
        var visual = new DrawingVisual();
        var scale = Math.Min(dialog.PrintableAreaWidth / image.PixelWidth, dialog.PrintableAreaHeight / image.PixelHeight);
        using (var drawing = visual.RenderOpen())
            drawing.DrawImage(image, new Rect(0, 0, image.PixelWidth * scale, image.PixelHeight * scale));
        dialog.PrintVisual(visual, "GameSnap");
    });

    private void Paint_Click(object sender, RoutedEventArgs e) => Guard(() =>
    {
        var path = PrepareExport();
        var process = new System.Diagnostics.ProcessStartInfo("mspaint.exe");
        process.ArgumentList.Add(path);
        System.Diagnostics.Process.Start(process);
    });

    private string PrepareExport()
    {
        var folder = Path.Combine(Path.GetTempPath(), "GameSnap");
        Directory.CreateDirectory(folder);
        foreach (var file in new DirectoryInfo(folder).EnumerateFiles("分享_*.png"))
        {
            if (file.LastWriteTime > DateTime.Now.AddDays(-1)) continue;
            try { file.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        var path = Path.Combine(folder, $"分享_{Guid.NewGuid():N}.png");
        Settings.WriteImage(ImageEditor.Flatten(), path);
        return path;
    }

    private async void Share_Click(object sender, RoutedEventArgs e)
    {
        try { await TextTools.Share(new WindowInteropHelper(this).Handle, PrepareExport()); }
        catch (Exception error) { Report(error); }
    }

    private async void Ocr_Click(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        button.IsEnabled = false;
        var original = ImageEditor.Image;
        try
        {
            var document = await TextTools.Recognize(ImageEditor.Flatten());
            if (ImageEditor.Image == original)
                TextTools.ShowResult(this, document, ImageEditor.Redact, SetStatus);
        }
        catch (Exception error) { Report(error); }
        finally { button.IsEnabled = true; }
    }

    private void Guard(Action action)
    {
        try { action(); }
        catch (Exception error) { Report(error); }
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (HomePage.IsVisible && Keyboard.Modifiers == ModifierKeys.Alt)
        {
            e.Handled = true;
            switch (e.SystemKey)
            {
                case Key.M: ModeChoice.Focus(); ModeChoice.IsDropDownOpen = true; break;
                case Key.D: DelayChoice.Focus(); DelayChoice.IsDropDownOpen = true; break;
                case Key.N: Capture_Click(this, e); break;
                default: e.Handled = false; break;
            }
            return;
        }
        if (!EditorPage.IsVisible || Keyboard.Modifiers != ModifierKeys.Control) return;
        e.Handled = true;
        if (e.Key == Key.S) _ = SaveImage(null);
        else if (e.Key == Key.C) Copy_Click(this, e);
        else if (e.Key == Key.Z) ImageEditor.Undo();
        else if (e.Key == Key.Y) ImageEditor.Redo();
        else e.Handled = false;
    }
}
