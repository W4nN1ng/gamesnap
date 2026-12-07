using System.Runtime.InteropServices;
using System.Text;

namespace GameSnap;

internal static partial class Native
{
    [StructLayout(LayoutKind.Sequential)]
    internal record struct Point(int X, int Y);

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Rect(int Left, int Top, int Right, int Bottom)
    {
        internal int Width => Right - Left;
        internal int Height => Bottom - Top;
        internal Int32Rect RelativeTo(Rect origin) => new(Left - origin.Left, Top - origin.Top, Width, Height);

        internal Rect Intersect(Rect other) => new(Math.Max(Left, other.Left), Math.Max(Top, other.Top),
            Math.Min(Right, other.Right), Math.Min(Bottom, other.Bottom));

        internal bool Contains(Point point) => point.X >= Left && point.X < Right && point.Y >= Top && point.Y < Bottom;
    }

    internal record Display(nint Handle, Rect Bounds);
    internal record struct WindowTarget(nint Handle, Rect Bounds);

    private delegate bool MonitorCallback(nint monitor, nint dc, ref Rect rect, nint data);
    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorCallback callback, nint data);
    private delegate bool WindowCallback(nint window, nint data);
    [DllImport("user32.dll")]
    private static extern bool EnumWindows(WindowCallback callback, nint data);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowVisible(nint window);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsIconic(nint window);
    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static partial int GetWindowStyle(nint window, int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint window, StringBuilder name, int capacity);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(nint window, out Rect bounds);
    [LibraryImport("user32.dll")] internal static partial nint GetForegroundWindow();
    [LibraryImport("user32.dll")] internal static partial nint MonitorFromWindow(nint window, uint flags);
    [LibraryImport("user32.dll")] private static partial nint MonitorFromPoint(Point point, uint flags);
    [LibraryImport("user32.dll")] internal static partial nint WindowFromPoint(Point point);
    [LibraryImport("user32.dll")] internal static partial nint GetAncestor(nint window, uint flags);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetCursorPos(out Point point);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [LibraryImport("dwmapi.dll")] internal static partial int DwmFlush();
    [LibraryImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static partial int GetDwmInt(nint window, int attribute, out int value, int size);
    [LibraryImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static partial int GetDwmRect(nint window, int attribute, out Rect bounds, int size);
    [LibraryImport("dwmapi.dll")] internal static partial int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
    [LibraryImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool RegisterHotKey(nint window, int id, uint modifiers, uint key);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool UnregisterHotKey(nint window, int id);
    [LibraryImport("shell32.dll")] private static partial int SHGetKnownFolderPath(in Guid folder, uint flags, nint token, out nint path);

    internal static Display[] Displays()
    {
        var displays = new List<Display>();
        EnumDisplayMonitors(0, 0, (nint handle, nint _, ref Rect area, nint data) =>
        {
            displays.Add(new Display(handle, area));
            return true;
        }, 0);
        if (displays.Count == 0) throw new InvalidOperationException("找不到已连接的显示器。");
        return displays.ToArray();
    }

    internal static nint ActiveMonitor(nint foreground)
    {
        if (foreground != 0) return MonitorFromWindow(foreground, 2);
        GetCursorPos(out var cursor);
        return MonitorFromPoint(cursor, 2);
    }

    internal static Rect MonitorBoundsAt(Point cursor) => Displays().First(display =>
        display.Handle == MonitorFromPoint(cursor, 2)).Bounds;

    internal static WindowTarget[] CaptureWindows(Rect desktop)
    {
        const int extendedStyle = -20, transparent = 0x20;
        const int extendedFrameBounds = 9, cloaked = 14;
        var targets = new List<WindowTarget>();
        var className = new StringBuilder(128);
        EnumWindows((window, _) =>
        {
            if (!IsWindowVisible(window) || IsIconic(window) || (GetWindowStyle(window, extendedStyle) & transparent) != 0 ||
                (GetDwmInt(window, cloaked, out var hidden, sizeof(int)) == 0 && hidden != 0))
                return true;
            className.Clear();
            GetClassName(window, className, className.Capacity);
            if (className.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
                return true;
            if (GetDwmRect(window, extendedFrameBounds, out var bounds, 4 * sizeof(int)) != 0 &&
                !GetWindowRect(window, out bounds))
                return true;
            var visible = bounds.Intersect(desktop);
            if (visible.Width > 0 && visible.Height > 0)
                targets.Add(new WindowTarget(window, visible));
            return true;
        }, 0);
        return targets.ToArray();
    }

    internal static string PicturesFolder()
    {
        var pictures = new Guid("33E28130-4E1E-4676-835A-98395C3BC3BB");
        if (SHGetKnownFolderPath(in pictures, 0, 0, out var path) != 0)
            return Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        try { return Marshal.PtrToStringUni(path)!; }
        finally { Marshal.FreeCoTaskMem(path); }
    }
}
