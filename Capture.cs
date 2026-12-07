using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace GameSnap;

internal sealed record Screenshot(BitmapSource Image, Native.Rect Bounds, string Source);

internal static class Capture
{
    private const int AccessLost = unchecked((int)0x887A0026);
    private const int WaitTimeout = unchecked((int)0x887A0027);

    internal static async Task<Screenshot> DisplayAsync(nint monitor)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var display = Native.Displays().FirstOrDefault(item => item.Handle == monitor)
                    ?? throw new InvalidOperationException("目标显示器已断开。");
                using var reader = new DesktopReader(display.Handle);
                for (int sample = 0; sample < 3; sample++)
                {
                    var image = reader.Read(sample == 0 ? 300u : 85u);
                    if (image is not null && HasVisiblePixels(image))
                        return new Screenshot(image, AtOrigin(display.Bounds, image), "DXGI");
                }
                throw new TimeoutException("没有收到可用的显示帧。");
            }
            catch (Exception error) when (error is not ProtectedContentException && attempt < 2)
            {
                await Task.Delay(attempt == 0 ? 45 : 100).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not ProtectedContentException)
            {
                var display = Native.Displays().FirstOrDefault(item => item.Handle == monitor);
                if (display is null) throw;
                try
                {
                    var image = await WinCapture.SnapshotAsync(monitor, false).ConfigureAwait(false);
                    if (!HasVisiblePixels(image)) throw new InvalidOperationException("显示器返回了全黑画面。");
                    return new Screenshot(image, AtOrigin(display.Bounds, image), "WGC");
                }
                catch (Exception fallback)
                {
                    throw new InvalidOperationException("当前显示模式没有返回可用画面。请在画面稳定后重试。",
                        new AggregateException(error, fallback));
                }
            }
        }
    }

    private static Native.Rect AtOrigin(Native.Rect bounds, BitmapSource image) =>
        new(bounds.Left, bounds.Top, bounds.Left + image.PixelWidth, bounds.Top + image.PixelHeight);

    private static bool HasVisiblePixels(BitmapSource source)
    {
        var pixels = new byte[4];
        for (int row = 1; row <= 7; row++)
        for (int column = 1; column <= 7; column++)
        {
            int x = source.PixelWidth * column / 8, y = source.PixelHeight * row / 8;
            source.CopyPixels(new Int32Rect(x, y, 1, 1), pixels, 4, 0);
            if (pixels[0] != 0 || pixels[1] != 0 || pixels[2] != 0) return true;
        }
        // The grid is a fast check. Clip a row at a time so small, bright elements still count.
        var scan = new byte[source.PixelWidth * 4];
        for (int y = 0; y < source.PixelHeight; y++)
        {
            source.CopyPixels(new Int32Rect(0, y, source.PixelWidth, 1), scan, scan.Length, 0);
            for (int x = 0; x < scan.Length; x += 4)
                if ((scan[x] | scan[x + 1] | scan[x + 2]) != 0) return true;
        }
        return false;
    }

    internal static async Task<Screenshot> DesktopAsync()
    {
        var monitors = Native.Displays();
        var captures = await Task.WhenAll(monitors.Select(monitor => Task.Run(() => DisplayAsync(monitor.Handle))))
            .ConfigureAwait(false);
        if (captures.Length == 1) return captures[0];
        var virtualBounds = new Native.Rect(captures.Min(frame => frame.Bounds.Left), captures.Min(frame => frame.Bounds.Top),
            captures.Max(frame => frame.Bounds.Right), captures.Max(frame => frame.Bounds.Bottom));
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawRectangle(Brushes.Black, null, new Rect(0, 0, virtualBounds.Width, virtualBounds.Height));
            foreach (var capture in captures)
                context.DrawImage(capture.Image, new Rect(capture.Bounds.Left - virtualBounds.Left,
                    capture.Bounds.Top - virtualBounds.Top, capture.Image.PixelWidth, capture.Image.PixelHeight));
        }
        var result = new RenderTargetBitmap(virtualBounds.Width, virtualBounds.Height, 96, 96, PixelFormats.Pbgra32);
        result.Render(visual);
        result.Freeze();
        return new Screenshot(result, virtualBounds, string.Join(" + ", captures.Select(frame => frame.Source).Distinct()));
    }

    internal sealed class ProtectedContentException() : InvalidOperationException("该显示器包含受 Windows 保护的画面。");

    internal sealed class DesktopReader : IDisposable
    {
        private readonly IDXGIOutputDuplication _duplication;
        private readonly TextureReader _reader;
        private readonly ModeRotation _rotation;

        internal DesktopReader(nint monitor)
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint i = 0; factory.EnumAdapters1(i, out var adapter).Success; i++)
            {
                using (adapter)
                {
                    for (uint j = 0; adapter.EnumOutputs(j, out var output).Success; j++)
                    {
                        using (output)
                        {
                            if (output.Description.Monitor != monitor) continue;
                            using var output1 = output.QueryInterface<IDXGIOutput1>();
                            _rotation = output.Description.Rotation;
                            var reader = new TextureReader(adapter);
                            try { _duplication = output1.DuplicateOutput(reader.Device); }
                            catch { reader.Dispose(); throw; }
                            _reader = reader;
                            return;
                        }
                    }
                }
            }
            throw new InvalidOperationException("显示适配器未提供桌面复制接口。");
        }

        internal BitmapSource? Read(uint timeout, Int32Rect? crop = null)
        {
            var status = _duplication.AcquireNextFrame(timeout, out var info, out var resource);
            if (status.Code == WaitTimeout) return null;
            if (status.Code == AccessLost) throw new InvalidOperationException("显示模式已切换。");
            status.CheckError();
            try
            {
                using (resource)
                {
                    if (info.ProtectedContentMaskedOut) throw new ProtectedContentException();
                    using var texture = resource.QueryInterface<ID3D11Texture2D>();
                    var angle = _rotation switch
                    {
                        ModeRotation.Rotate90 => 90,
                        ModeRotation.Rotate180 => 180,
                        ModeRotation.Rotate270 => 270,
                        _ => 0
                    };
                    if (angle == 0) return _reader.Copy(texture, crop);
                    var image = new TransformedBitmap(_reader.Copy(texture), new RotateTransform(angle));
                    BitmapSource result = crop is { } region ? new CroppedBitmap(image, region) : image;
                    result.Freeze();
                    return result;
                }
            }
            finally { _duplication.ReleaseFrame(); }
        }

        public void Dispose()
        {
            _duplication.Dispose();
            _reader.Dispose();
        }
    }

    internal sealed class TextureReader : IDisposable
    {
        private readonly ID3D11DeviceContext _context;
        private ID3D11Texture2D? _staging;
        internal ID3D11Device Device { get; }

        internal TextureReader(IDXGIAdapter? adapter = null)
        {
            D3D11.D3D11CreateDevice(adapter, adapter is null ? DriverType.Hardware : DriverType.Unknown,
                DeviceCreationFlags.BgraSupport, [FeatureLevel.Level_11_0, FeatureLevel.Level_10_1],
                out var device, out _, out var context).CheckError();
            Device = device!;
            _context = context!;
        }

        internal BitmapSource Copy(ID3D11Texture2D texture, Int32Rect? crop = null)
        {
            var description = texture.Description;
            int width = crop?.Width ?? (int)description.Width, height = crop?.Height ?? (int)description.Height;
            if (width <= 0 || height <= 0 || (crop is { } area &&
                (area.X < 0 || area.Y < 0 || area.X + width > description.Width || area.Y + height > description.Height)))
                throw new InvalidOperationException("捕获区域超出当前画面。");
            if (_staging is null || _staging.Description.Width != width || _staging.Description.Height != height ||
                _staging.Description.Format != description.Format)
            {
                _staging?.Dispose();
                _staging = Device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)width,
                    Height = (uint)height,
                    ArraySize = 1,
                    MipLevels = 1,
                    Format = description.Format,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Staging,
                    CPUAccessFlags = CpuAccessFlags.Read
                });
            }
            if (crop is { } box)
                _context.CopySubresourceRegion(_staging, 0, 0, 0, 0, texture, 0,
                    new Vortice.Mathematics.Box(box.X, box.Y, 0, box.X + width, box.Y + height, 1));
            else
                _context.CopyResource(_staging, texture);
            var data = _context.Map(_staging, 0, MapMode.Read);
            try
            {
                var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null,
                    data.DataPointer, checked((int)data.RowPitch * (height - 1) + width * 4), (int)data.RowPitch);
                image.Freeze();
                return image;
            }
            finally { _context.Unmap(_staging, 0); }
        }

        public void Dispose()
        {
            _staging?.Dispose();
            _context.Dispose();
            Device.Dispose();
        }
    }
}

internal static class WinCapture
{
    private static readonly Guid ItemId = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid ItemInteropId = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid SurfaceAccessId = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");

    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint graphicsDevice);

    internal static async Task<BitmapSource> SnapshotAsync(nint target, bool window)
    {
        if (target == 0 || !GraphicsCaptureSession.IsSupported())
            throw new InvalidOperationException("Windows 图形捕获不可用。");
        using var reader = new Capture.TextureReader();
        using var dxgiDevice = reader.Device.QueryInterface<IDXGIDevice>();
        Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out var devicePtr));
        IDirect3DDevice device;
        try { device = MarshalInterface<IDirect3DDevice>.FromAbi(devicePtr); }
        finally { Marshal.Release(devicePtr); }
        var item = GetItem(target, window);
        using var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, item.Size);
        using var session = pool.CreateCaptureSession(item);
        session.IsCursorCaptureEnabled = false;
        var received = new TaskCompletionSource<Direct3D11CaptureFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        Windows.Foundation.TypedEventHandler<Direct3D11CaptureFramePool, object> onFrame = (sender, _) =>
        {
            try
            {
                var frame = sender.TryGetNextFrame();
                if (frame is not null && !received.TrySetResult(frame)) frame.Dispose();
            }
            catch (Exception error) { received.TrySetException(error); }
        };
        pool.FrameArrived += onFrame;
        try
        {
            session.StartCapture();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var registered = timeout.Token.Register(() => received.TrySetException(new TimeoutException("窗口或显示器没有返回画面。")));
            using var frame = await received.Task.ConfigureAwait(false);
            using var texture = GetTexture(frame.Surface);
            int width = Math.Min(frame.ContentSize.Width, (int)texture.Description.Width);
            int height = Math.Min(frame.ContentSize.Height, (int)texture.Description.Height);
            return reader.Copy(texture, new Int32Rect(0, 0, width, height));
        }
        finally
        {
            pool.FrameArrived -= onFrame;
            GC.KeepAlive(device);
        }
    }

    private static unsafe GraphicsCaptureItem GetItem(nint handle, bool window)
    {
        using var factory = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem", ItemInteropId);
        nint pointer = factory.ThisPtr;
        var table = *(nint**)pointer;
        var create = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)table[window ? 3 : 4];
        Guid id = ItemId;
        nint item;
        Marshal.ThrowExceptionForHR(create(pointer, handle, &id, &item));
        try { return MarshalInspectable<GraphicsCaptureItem>.FromAbi(item); }
        finally { Marshal.Release(item); }
    }

    private static unsafe ID3D11Texture2D GetTexture(IDirect3DSurface surface)
    {
        using var reference = MarshalInterface<IDirect3DSurface>.CreateMarshaler(surface);
        var iid = SurfaceAccessId;
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(reference.ThisPtr, in iid, out var access));
        try
        {
            var get = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(nint**)access)[3];
            var textureId = typeof(ID3D11Texture2D).GUID;
            nint pointer;
            Marshal.ThrowExceptionForHR(get(access, &textureId, &pointer));
            return new ID3D11Texture2D(pointer);
        }
        finally { Marshal.Release(access); }
    }
}
