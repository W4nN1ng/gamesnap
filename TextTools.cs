using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.RegularExpressions;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage;
using WinRT;
using Clipboard = System.Windows.Clipboard;

namespace GameSnap;

internal static partial class TextTools
{
    internal sealed record Word(int Start, int Length, Rect Bounds);
    internal sealed record RecognizedText(string Text, IReadOnlyList<Word> Words);

    [GeneratedRegex(@"[\p{L}0-9._%+\-]+@[\p{L}0-9.\-]+\.[\p{L}]{2,}|(?<!\d)(?:\+?\d[\d().\- ]{5,}\d)(?!\d)", RegexOptions.CultureInvariant)]
    private static partial Regex PrivateText();

    internal static async Task<RecognizedText> Recognize(BitmapSource source)
    {
        var engine = OcrEngine.TryCreateFromUserProfileLanguages()
            ?? throw new InvalidOperationException("Windows 没有可用的 OCR 语言。请在系统语言设置中安装文字识别支持。");
        double max = OcrEngine.MaxImageDimension;
        double scale = Math.Min(1, max / Math.Max(source.PixelWidth, source.PixelHeight));
        BitmapSource input = scale < 1 ? new TransformedBitmap(source, new ScaleTransform(scale, scale)) : source;
        input = new FormatConvertedBitmap(input, PixelFormats.Bgra32, null, 0);
        var bytes = new byte[input.PixelWidth * input.PixelHeight * 4];
        input.CopyPixels(bytes, input.PixelWidth * 4, 0);
        using var bitmap = new SoftwareBitmap(BitmapPixelFormat.Bgra8, input.PixelWidth, input.PixelHeight, BitmapAlphaMode.Ignore);
        bitmap.CopyFromBuffer(bytes.AsBuffer());
        var result = await engine.RecognizeAsync(bitmap);
        var text = new StringBuilder();
        var words = new List<Word>();
        foreach (var line in result.Lines)
        {
            string lineText = line.Text;
            var offset = 0;
            foreach (var word in line.Words)
            {
                int index = lineText.IndexOf(word.Text, offset, StringComparison.Ordinal);
                if (index < 0) continue;
                var bounds = word.BoundingRect;
                words.Add(new Word(text.Length + index, word.Text.Length,
                    new Rect(bounds.X / scale, bounds.Y / scale, bounds.Width / scale, bounds.Height / scale)));
                offset = index + word.Text.Length;
            }
            text.Append(lineText).Append('\n');
        }
        return new RecognizedText(text.ToString(), words);
    }

    internal static void ShowResult(Window owner, RecognizedText document, Action<IEnumerable<Rect>> redact, Action<string> status)
    {
        if (document.Words.Count == 0)
        {
            status("未从截图中识别出文字。");
            return;
        }
        var popup = new Window
        {
            Owner = owner, WindowStartupLocation = WindowStartupLocation.CenterOwner, Title = "截图文字识别",
            Width = 620, Height = 430, MinWidth = 480, MinHeight = 300,
            FontFamily = owner.FontFamily, FontSize = 14, ShowInTaskbar = false,
            Background = (Brush)owner.FindResource("Background"), Foreground = owner.Foreground
        };
        var editor = new TextBox
        {
            Text = document.Text, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        var layout = new DockPanel { Margin = new Thickness(15) };
        var actions = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        void Add(string label, Action action)
        {
            var button = new Button { Content = label, Margin = new Thickness(0, 0, 6, 5), Focusable = false };
            button.Click += (_, _) =>
            {
                try { action(); }
                catch (Exception error) { status(error.Message); popup.Close(); }
            };
            actions.Children.Add(button);
        }
        void Redact(IEnumerable<(int Start, int Length)> ranges)
        {
            var selected = ranges.ToArray();
            var areas = document.Words
                .Where(word => selected.Any(range => word.Start < range.Start + range.Length && word.Start + word.Length > range.Start))
                .Select(word => word.Bounds).ToArray();
            if (areas.Length == 0) { status("未找到可遮盖的文字区域。"); popup.Close(); return; }
            redact(areas);
            status($"已遮盖 {areas.Length} 处文字，保存后应用到文件。");
            popup.Close();
        }
        Add("复制全部", () => { Clipboard.SetText(editor.Text); status("已复制全部文字"); popup.Close(); });
        Add("复制选中文字", () =>
        {
            if (editor.SelectionLength == 0) { editor.Focus(); return; }
            Clipboard.SetText(editor.SelectedText);
            status("已复制选中文字");
            popup.Close();
        });
        Add("遮盖选中文字", () =>
        {
            if (editor.SelectionLength == 0) { editor.Focus(); return; }
            // WPF normalizes displayed line endings to CRLF.
            int start = editor.Text[..editor.SelectionStart].Replace("\r", "").Length;
            Redact([(start, editor.SelectedText.Replace("\r", "").Length)]);
        });
        Add("遮盖邮箱和电话", () => Redact(PrivateText().Matches(document.Text).Cast<Match>()
            .Select(match => (match.Index, match.Length))));
        DockPanel.SetDock(actions, Dock.Top);
        layout.Children.Add(actions);
        layout.Children.Add(editor);
        popup.Content = layout;
        popup.ShowDialog();
    }

    internal static async Task Share(nint window, string path)
    {
        var file = await StorageFile.GetFileFromPathAsync(path);
        OpenShareSheet(window, file);
    }

    private static unsafe void OpenShareSheet(nint window, StorageFile file)
    {
        var interopId = new Guid("3A3DCD6C-3EAB-43DC-BCDE-45671CE800C8");
        var managerId = new Guid("A5CAEE9B-8708-49D1-8D36-67D25A8DA00C");
        using var factory = ActivationFactory.Get("Windows.ApplicationModel.DataTransfer.DataTransferManager", interopId);
        var table = *(nint**)factory.ThisPtr;
        var getManager = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)table[3];
        var showPane = (delegate* unmanaged[Stdcall]<nint, nint, int>)table[4];
        nint pointer;
        Marshal.ThrowExceptionForHR(getManager(factory.ThisPtr, window, &managerId, &pointer));
        DataTransferManager manager;
        try { manager = MarshalInspectable<DataTransferManager>.FromAbi(pointer); }
        finally { Marshal.Release(pointer); }
        Windows.Foundation.TypedEventHandler<DataTransferManager, DataRequestedEventArgs>? handler = null;
        handler = (sender, args) =>
        {
            sender.DataRequested -= handler;
            args.Request.Data.Properties.Title = "GameSnap 截图";
            args.Request.Data.SetStorageItems([file]);
        };
        manager.DataRequested += handler;
        try { Marshal.ThrowExceptionForHR(showPane(factory.ThisPtr, window)); }
        catch { manager.DataRequested -= handler; throw; }
    }
}
