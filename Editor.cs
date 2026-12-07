using System.Globalization;

namespace GameSnap;

internal enum EditTool { Pen, Highlighter, Eraser, Rectangle, Ellipse, Line, Arrow, Emoji, Crop }

internal sealed class Editor : FrameworkElement
{
    private sealed record Mark(EditTool Tool, Point[] Points, Color Color, double Width, string Emoji);
    private sealed record State(BitmapSource Image, IReadOnlyList<Mark> Marks);

    private readonly Stack<State> _undo = new(), _redo = new();
    private State? _state;
    private readonly List<Point> _stroke = [];
    private Point _cursor;
    private Rect _viewport;
    private double _scale = 1;
    internal event Action? Changed;
    internal EditTool Tool { get; set; }
    internal Color Ink { get; set; } = Color.FromRgb(178, 243, 95);
    internal double StrokeWidth { get; set; } = 4;
    internal double Zoom { get; set; } = 1;
    internal string Emoji { get; set; } = "⭐";
    internal BitmapSource? Image => _state?.Image;

    public Editor() { ClipToBounds = true; Cursor = Cursors.Cross; }

    internal void SetImage(BitmapSource image)
    {
        _undo.Clear();
        _redo.Clear();
        _state = new State(image, []);
        Zoom = 1;
        UpdateView();
    }

    internal void SetZoom(double zoom)
    {
        Zoom = zoom;
        InvalidateVisual();
    }

    private void UpdateView()
    {
        InvalidateVisual();
        Changed?.Invoke();
    }

    internal void Undo()
    {
        if (_state is null || !_undo.TryPop(out var state)) return;
        _redo.Push(_state);
        _state = state;
        UpdateView();
    }

    internal void Redo()
    {
        if (_state is null || !_redo.TryPop(out var state)) return;
        _undo.Push(_state);
        _state = state;
        UpdateView();
    }

    private void Commit(State state)
    {
        if (_state is null) return;
        _undo.Push(_state);
        while (_undo.Count > 40)
        {
            var newest = _undo.Take(40).Reverse().ToArray();
            _undo.Clear();
            foreach (var saved in newest) _undo.Push(saved);
        }
        _state = state;
        _redo.Clear();
        UpdateView();
    }

    internal void Rotate()
    {
        if (_state is null) return;
        var image = new TransformedBitmap(Flatten(), new RotateTransform(90));
        image.Freeze();
        Commit(new State(image, []));
    }

    internal void Redact(IEnumerable<Rect> areas)
    {
        var image = Flatten();
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(image, new Rect(0, 0, image.PixelWidth, image.PixelHeight));
            foreach (var area in areas) dc.DrawRectangle(Brushes.Black, null, area);
        }
        Commit(new State(Render(visual, image.PixelWidth, image.PixelHeight), []));
    }

    internal BitmapSource Flatten()
    {
        var state = _state ?? throw new InvalidOperationException("请先打开一张图片。");
        if (state.Marks.Count == 0) return state.Image;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen()) DrawImage(dc, state);
        return Render(visual, state.Image.PixelWidth, state.Image.PixelHeight);
    }

    private static BitmapSource Render(DrawingVisual visual, int width, int height)
    {
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
        if (_state is null || ActualWidth <= 0 || ActualHeight <= 0) return;
        var image = _state.Image;
        _scale = Math.Min(ActualWidth / image.PixelWidth, ActualHeight / image.PixelHeight) * Zoom;
        var width = image.PixelWidth * _scale;
        var height = image.PixelHeight * _scale;
        _viewport = new Rect((ActualWidth - width) / 2, (ActualHeight - height) / 2, width, height);
        dc.PushClip(new RectangleGeometry(_viewport));
        dc.PushTransform(new TranslateTransform(_viewport.X, _viewport.Y));
        dc.PushTransform(new ScaleTransform(_scale, _scale));
        DrawImage(dc, _state);
        if (_stroke.Count > 0)
        {
            if (Tool == EditTool.Crop)
                dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)),
                    new Pen(Brushes.White, 1 / _scale) { DashStyle = DashStyles.Dash }, new Rect(_stroke[0], _cursor));
            else if (Tool != EditTool.Eraser)
                DrawMark(dc, CurrentMark());
        }
    }

    private static void DrawImage(DrawingContext dc, State state)
    {
        dc.DrawImage(state.Image, new Rect(0, 0, state.Image.PixelWidth, state.Image.PixelHeight));
        foreach (var mark in state.Marks) DrawMark(dc, mark);
    }

    private static void DrawMark(DrawingContext dc, Mark mark)
    {
        var start = mark.Points[0];
        var end = mark.Points[^1];
        var brush = new SolidColorBrush(mark.Color);
        var pen = new Pen(brush, mark.Width)
        {
            StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round
        };
        var bounds = new Rect(start, end);
        switch (mark.Tool)
        {
            case EditTool.Ellipse:
                dc.DrawGeometry(null, pen, new EllipseGeometry(bounds));
                break;
            case EditTool.Rectangle:
                dc.DrawRectangle(null, pen, bounds);
                break;
            case EditTool.Line:
                dc.DrawLine(pen, start, end);
                break;
            case EditTool.Arrow:
                dc.DrawLine(pen, start, end);
                if ((end - start).Length <= 1) break;
                Vector direction = end - start;
                direction.Normalize();
                var side = new Vector(-direction.Y, direction.X);
                double length = Math.Max(mark.Width * 3, 12);
                dc.DrawLine(pen, end, end - direction * length + side * length * .5);
                dc.DrawLine(pen, end, end - direction * length - side * length * .5);
                break;
            case EditTool.Emoji:
                var text = new FormattedText(mark.Emoji, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                    new Typeface("Segoe UI Emoji"), mark.Width, brush, 1);
                dc.DrawText(text, start - new Vector(text.Width / 2, text.Height / 2));
                break;
            default:
                if (mark.Points.All(point => point == start))
                {
                    dc.DrawEllipse(brush, null, start, mark.Width / 2, mark.Width / 2);
                    break;
                }
                var path = new StreamGeometry();
                using (var geometry = path.Open())
                {
                    geometry.BeginFigure(start, false, false);
                    geometry.PolyLineTo(mark.Points.Skip(1).ToArray(), true, true);
                }
                dc.DrawGeometry(null, pen, path);
                break;
        }
    }

    private Point ImagePoint(Point cursor) => new(
        Math.Clamp((cursor.X - _viewport.X) / _scale, 0, _state!.Image.PixelWidth),
        Math.Clamp((cursor.Y - _viewport.Y) / _scale, 0, _state.Image.PixelHeight));

    private Mark CurrentMark()
    {
        var points = Tool is EditTool.Highlighter or EditTool.Pen ? _stroke.Append(_cursor).ToArray() : new[] { _stroke[0], _cursor };
        var ink = Ink;
        var width = StrokeWidth / _scale;
        if (Tool == EditTool.Highlighter) { ink.A = 90; width *= 4; }
        if (Tool == EditTool.Emoji) width *= 9;
        return new Mark(Tool, points, ink, width, Emoji);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (_state is null || !_viewport.Contains(e.GetPosition(this))) return;
        _stroke.Clear();
        _cursor = ImagePoint(e.GetPosition(this));
        _stroke.Add(_cursor);
        CaptureMouse();
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!IsMouseCaptured || _state is null || _stroke.Count == 0) return;
        _cursor = ImagePoint(e.GetPosition(this));
        if (Tool is EditTool.Pen or EditTool.Highlighter or EditTool.Eraser &&
            (_cursor - _stroke[^1]).Length > 1 / _scale) _stroke.Add(_cursor);
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_state is null || _stroke.Count == 0) return;
        _cursor = ImagePoint(e.GetPosition(this));
        if (Tool == EditTool.Crop)
        {
            var area = new Rect(_stroke[0], _cursor);
            if (area.Width >= 3 && area.Height >= 3)
            {
                var image = new CroppedBitmap(Flatten(), Selection.PixelBounds(area, _state.Image));
                image.Freeze();
                Commit(new State(image, []));
            }
        }
        else if (Tool == EditTool.Eraser)
        {
            var hits = _stroke.Append(_cursor).ToArray();
            var kept = _state.Marks.Where(mark => !hits.Any(point => Hit(mark, point, Math.Max(6 / _scale, mark.Width / 2)))).ToArray();
            if (kept.Length != _state.Marks.Count) Commit(new State(_state.Image, kept));
        }
        else Commit(new State(_state.Image, _state.Marks.Append(CurrentMark()).ToArray()));
        _stroke.Clear();
        ReleaseMouseCapture();
        InvalidateVisual();
    }

    private static bool Hit(Mark mark, Point point, double tolerance)
    {
        var bounds = new Rect(mark.Points[0], mark.Points[^1]);
        if (mark.Tool == EditTool.Rectangle)
        {
            var border = new RectangleGeometry(bounds);
            return border.StrokeContains(new Pen(Brushes.Black, tolerance * 2), point);
        }
        if (mark.Tool == EditTool.Ellipse)
            return new EllipseGeometry(bounds).StrokeContains(new Pen(Brushes.Black, tolerance * 2), point);
        if (mark.Tool == EditTool.Emoji) return (point - mark.Points[0]).Length < mark.Width;
        for (int i = 1; i < mark.Points.Length; i++)
        {
            Point start = mark.Points[i - 1];
            Vector segment = mark.Points[i] - start;
            double fraction = segment.LengthSquared > 0 ? Math.Clamp(Vector.Multiply(point - start, segment) / segment.LengthSquared, 0, 1) : 0;
            if ((point - (start + segment * fraction)).Length <= tolerance) return true;
        }
        return false;
    }
}
