using System.Windows.Interop;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;

namespace GameSnap;

internal enum CaptureMode { Rectangle, Freeform, Window, Fullscreen, Color, Smart, Recording }

internal sealed class Selection : FrameworkElement
{
    private readonly Screenshot _screen;
    private readonly Native.WindowTarget[] _windows;
    private readonly List<Point> _points = [];
    private readonly Dictionary<CaptureMode, Button> _modeButtons = [];
    private readonly Brush _shade = new SolidColorBrush(Color.FromArgb(156, 6, 12, 15));
    private readonly Brush _accent = new SolidColorBrush(Color.FromRgb(178, 243, 95));
    private Point _cursor;
    private Native.WindowTarget _pointedWindow;
    private TextBlock? _hint;
    private Window _window = null!;

    internal CaptureMode Mode { get; private set; }
    internal Geometry? Region { get; private set; }
    internal Native.Point ScreenPoint { get; private set; }
    internal nint SelectedWindow { get; private set; }

    private Selection(Screenshot screen, CaptureMode mode)
    {
        _screen = screen;
        Mode = mode;
        _windows = mode is CaptureMode.Rectangle or CaptureMode.Freeform or CaptureMode.Window
            ? Native.CaptureWindows(screen.Bounds) : [];
        Cursor = Cursors.Cross;
        Focusable = true;
    }

    internal static Selection? Pick(Screenshot screen, CaptureMode mode, out CaptureMode currentMode)
    {
        var content = new Selection(screen, mode);
        var window = new Window
        {
            Title = "GameSnap 截图模式",
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            Background = Brushes.Black,
            ShowInTaskbar = false,
            Topmost = true,
            Width = screen.Bounds.Width,
            Height = screen.Bounds.Height,
            UseLayoutRounding = true
        };
        content._window = window;
        window.Content = mode is CaptureMode.Rectangle or CaptureMode.Freeform or CaptureMode.Window
            ? content.WithModeBar() : content;
        void Position()
        {
            var rect = screen.Bounds;
            Native.SetWindowPos(new WindowInteropHelper(window).Handle, -1,
                rect.Left, rect.Top, rect.Width, rect.Height, 0x0010);
        }
        window.SourceInitialized += (_, _) => Position();
        window.Loaded += (_, _) => { Position(); content.Focus(); };
        window.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                window.DialogResult = false;
                return;
            }
            if (content._modeButtons.Count == 0 || Keyboard.Modifiers != ModifierKeys.None) return;
            var target = e.Key switch
            {
                Key.D1 or Key.NumPad1 => CaptureMode.Rectangle,
                Key.D2 or Key.NumPad2 => CaptureMode.Freeform,
                Key.D3 or Key.NumPad3 => CaptureMode.Window,
                Key.D4 or Key.NumPad4 => CaptureMode.Fullscreen,
                _ => (CaptureMode?)null
            };
            if (target is null) return;
            e.Handled = true;
            content.SelectMode(target.Value);
        };
        bool accepted = window.ShowDialog() == true;
        currentMode = content.Mode;
        return accepted ? content : null;
    }

    private Grid WithModeBar()
    {
        Brush PanelBrush(string key) => (Brush)Application.Current.FindResource(key);
        var modes = new UniformGrid { Rows = 1, Columns = 4 };
        AddMode(CaptureMode.Rectangle, "矩形", 1);
        AddMode(CaptureMode.Freeform, "自由形状", 2);
        AddMode(CaptureMode.Window, "窗口", 3);
        AddMode(CaptureMode.Fullscreen, "全屏", 4);

        void AddMode(CaptureMode mode, string label, int shortcut)
        {
            var button = new Button
            {
                Content = label,
                Padding = new Thickness(12, 5, 12, 5),
                Margin = new Thickness(3, 0, 3, 0),
                MinHeight = 32,
                FontSize = 13,
                ToolTip = $"{label}截图（{shortcut}）"
            };
            AutomationProperties.SetName(button, label + "截图");
            AutomationProperties.SetAcceleratorKey(button, shortcut.ToString());
            button.Click += (_, _) => SelectMode(mode);
            _modeButtons.Add(mode, button);
            modes.Children.Add(button);
        }

        _hint = new TextBlock
        {
            Margin = new Thickness(3, 8, 3, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = PanelBrush("Muted"),
            FontSize = 12
        };
        var stack = new StackPanel();
        stack.Children.Add(modes);
        stack.Children.Add(_hint);
        var panel = new Border
        {
            Background = PanelBrush("Panel"),
            BorderBrush = PanelBrush("Stroke"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(9, 9, 9, 8),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Cursor = Cursors.Arrow,
            Child = stack
        };
        var position = new Canvas();
        position.Children.Add(panel);
        var layout = new Grid();
        layout.Children.Add(this);
        layout.Children.Add(position);
        Native.GetCursorPos(out var cursor);
        var monitor = Native.MonitorBoundsAt(cursor);
        void Place()
        {
            double scaleX = layout.ActualWidth / _screen.Bounds.Width;
            double scaleY = layout.ActualHeight / _screen.Bounds.Height;
            double center = (monitor.Left - _screen.Bounds.Left + monitor.Width * .5) * scaleX;
            Canvas.SetLeft(panel, Math.Clamp(center - panel.ActualWidth / 2, 0, Math.Max(0, layout.ActualWidth - panel.ActualWidth)));
            Canvas.SetTop(panel, Math.Max(0, (monitor.Top - _screen.Bounds.Top) * scaleY) + 16);
        }
        layout.Loaded += (_, _) => Place();
        layout.SizeChanged += (_, _) => Place();
        panel.SizeChanged += (_, _) => Place();
        UpdateModeBar();
        return layout;
    }

    private void SelectMode(CaptureMode mode)
    {
        _points.Clear();
        if (IsMouseCaptured) ReleaseMouseCapture();
        Mode = mode;
        _pointedWindow = default;
        if (mode == CaptureMode.Fullscreen)
        {
            _window.DialogResult = true;
            return;
        }
        UpdateModeBar();
        InvalidateVisual();
    }

    private void UpdateModeBar()
    {
        if (_hint is null) return;
        _hint.Text = Hint + "    ·    Esc 取消";
        foreach (var (mode, button) in _modeButtons)
        {
            bool active = Mode == mode;
            button.Background = (Brush)Application.Current.FindResource(active ? "Accent" : "Surface");
            button.BorderBrush = (Brush)Application.Current.FindResource(active ? "Accent" : "Stroke");
            button.Foreground = active ? new SolidColorBrush(Color.FromRgb(21, 33, 21))
                : (Brush)Application.Current.FindResource("Foreground");
        }
    }

    private string Hint => Mode switch
    {
        CaptureMode.Freeform => "拖动鼠标绘制选区",
        CaptureMode.Window => "点击高亮窗口进行截图",
        CaptureMode.Color => "点击取色并复制 HEX",
        CaptureMode.Recording => "拖动鼠标选择录制区域",
        _ => "拖动鼠标选择截图区域"
    };

    protected override void OnRender(DrawingContext dc)
    {
        var bounds = new Rect(0, 0, ActualWidth, ActualHeight);
        dc.DrawImage(_screen.Image, bounds);
        if (ActualWidth == 0 || ActualHeight == 0) return;
        var geometry = Mode == CaptureMode.Window ? WindowOutline() : DragGeometry();
        var shade = new RectangleGeometry(bounds);
        dc.DrawGeometry(_shade, null, geometry is null ? shade : new CombinedGeometry(GeometryCombineMode.Exclude, shade, geometry));
        if (geometry is not null) dc.DrawGeometry(null, new Pen(_accent, 1.5), geometry);
        if (_hint is not null) return;
        var label = new FormattedText(Hint + "    ·    Esc 取消", System.Globalization.CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight, new Typeface("Microsoft YaHei UI"), 14, Brushes.White,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(17, 26, 31)), new Pen(_accent, 0.7),
            new Rect((ActualWidth - label.Width) / 2 - 16, 20, label.Width + 32, 38), 8, 8);
        dc.DrawText(label, new Point((ActualWidth - label.Width) / 2, 29));
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        _cursor = Clamp(e.GetPosition(this));
        if (Mode is CaptureMode.Window or CaptureMode.Color) return;
        _points.Clear();
        _points.Add(_cursor);
        CaptureMouse();
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        _cursor = Clamp(e.GetPosition(this));
        if (Mode == CaptureMode.Window)
        {
            Native.GetCursorPos(out var physical);
            var target = WindowAt(physical);
            if (target != _pointedWindow)
            {
                _pointedWindow = target;
                InvalidateVisual();
            }
            return;
        }
        if (!IsMouseCaptured) return;
        if (Mode == CaptureMode.Freeform && (_cursor - _points[^1]).Length > 2) _points.Add(_cursor);
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        if (_pointedWindow.Handle == 0) return;
        _pointedWindow = default;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        _cursor = Clamp(e.GetPosition(this));
        Native.GetCursorPos(out var physical);
        ScreenPoint = physical;
        if (Mode == CaptureMode.Window)
        {
            SelectedWindow = WindowAt(physical).Handle;
            if (SelectedWindow != 0) _window.DialogResult = true;
            return;
        }
        if (Mode == CaptureMode.Color)
        {
            _window.DialogResult = true;
            return;
        }
        if (_points.Count == 0) return;
        ReleaseMouseCapture();
        var geometry = DragGeometry();
        if (geometry is null || geometry.Bounds.Width < 3 || geometry.Bounds.Height < 3)
        {
            _points.Clear();
            InvalidateVisual();
            return;
        }
        var scale = new ScaleTransform(_screen.Image.PixelWidth / ActualWidth, _screen.Image.PixelHeight / ActualHeight);
        geometry.Transform = scale;
        Region = geometry;
        _window.DialogResult = true;
    }

    private Point Clamp(Point point) => new(Math.Clamp(point.X, 0, ActualWidth), Math.Clamp(point.Y, 0, ActualHeight));

    private Native.WindowTarget WindowAt(Native.Point point) => _windows.FirstOrDefault(window => window.Bounds.Contains(point));

    private Geometry? WindowOutline()
    {
        if (_pointedWindow.Handle == 0) return null;
        var box = _pointedWindow.Bounds.RelativeTo(_screen.Bounds);
        double scaleX = ActualWidth / _screen.Bounds.Width;
        double scaleY = ActualHeight / _screen.Bounds.Height;
        return new RectangleGeometry(new Rect(box.X * scaleX, box.Y * scaleY, box.Width * scaleX, box.Height * scaleY));
    }

    private Geometry? DragGeometry()
    {
        if (_points.Count == 0) return null;
        if (Mode != CaptureMode.Freeform) return new RectangleGeometry(new Rect(_points[0], _cursor));
        var outline = new StreamGeometry();
        using (var path = outline.Open())
        {
            path.BeginFigure(_points[0], true, true);
            path.PolyLineTo(_points.Skip(1).Append(_cursor).ToArray(), true, false);
        }
        return outline;
    }

    internal static Int32Rect PixelBounds(Rect box, BitmapSource image)
    {
        int x = Math.Clamp((int)Math.Floor(box.Left), 0, image.PixelWidth - 1);
        int y = Math.Clamp((int)Math.Floor(box.Top), 0, image.PixelHeight - 1);
        return new Int32Rect(x, y, Math.Clamp((int)Math.Ceiling(box.Right) - x, 1, image.PixelWidth - x),
            Math.Clamp((int)Math.Ceiling(box.Bottom) - y, 1, image.PixelHeight - y));
    }

    internal static BitmapSource Extract(BitmapSource source, Geometry region, CaptureMode mode)
    {
        var box = PixelBounds(region.Bounds, source);
        if (mode == CaptureMode.Freeform)
        {
            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen())
            {
                context.PushTransform(new TranslateTransform(-box.X, -box.Y));
                context.PushClip(region);
                context.DrawImage(source, new Rect(0, 0, source.PixelWidth, source.PixelHeight));
            }
            var result = new RenderTargetBitmap(box.Width, box.Height, 96, 96, PixelFormats.Pbgra32);
            result.Render(visual);
            result.Freeze();
            return result;
        }
        var cropped = new CroppedBitmap(source, box);
        cropped.Freeze();
        return mode == CaptureMode.Smart ? TrimUniformBorder(cropped) : cropped;
    }

    private static BitmapSource TrimUniformBorder(BitmapSource image)
    {
        var rgb = new FormatConvertedBitmap(image, PixelFormats.Bgr32, null, 0);
        int width = rgb.PixelWidth, height = rgb.PixelHeight, stride = width * 4;
        var data = new byte[stride * height];
        rgb.CopyPixels(data, stride, 0);
        bool Similar(int offset) =>
            Math.Abs(data[offset] - data[0]) + Math.Abs(data[offset + 1] - data[1]) + Math.Abs(data[offset + 2] - data[2]) <= 42;
        if (!Similar((width - 1) * 4) || !Similar((height - 1) * stride) || !Similar(data.Length - 4)) return image;
        int left = width, top = height, right = -1, bottom = -1;
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            if (Similar(y * stride + x * 4)) continue;
            left = Math.Min(left, x);
            right = Math.Max(right, x);
            top = Math.Min(top, y);
            bottom = Math.Max(bottom, y);
        }
        if (right - left < 8 || bottom - top < 8) return image;
        var trimmed = new CroppedBitmap(image, new Int32Rect(left, top, right - left + 1, bottom - top + 1));
        trimmed.Freeze();
        return trimmed;
    }
}
