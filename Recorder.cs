using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage.Streams;

namespace GameSnap;

internal sealed class Recorder
{
    private const int FramesPerSecond = 30;
    private const int SampleRate = 48000;
    private const int SamplesPerFrame = SampleRate / FramesPerSecond;
    private static readonly TimeSpan FrameTime = TimeSpan.FromSeconds(1d / FramesPerSecond);
    private readonly Native.Display _display;
    private readonly Int32Rect _area;
    private readonly bool _desktopAudio;
    private readonly bool _microphone;
    private readonly string _output;
    private int _stop;
    private long _stopTimestamp;

    internal Recorder(Native.Display display, Native.Rect area, Settings settings)
    {
        _display = display;
        _area = new Int32Rect(area.Left - display.Bounds.Left, area.Top - display.Bounds.Top,
            area.Width & ~1, area.Height & ~1);
        if (_area.Width < 16 || _area.Height < 16)
            throw new InvalidOperationException("录制区域至少需要 16 × 16 像素。");
        _desktopAudio = settings.DesktopAudio;
        _microphone = settings.Microphone;
        _output = settings.NewAlbumPath(".mp4");
    }

    internal void Stop()
    {
        Interlocked.CompareExchange(ref _stopTimestamp, Stopwatch.GetTimestamp(), 0);
        Volatile.Write(ref _stop, 1);
    }

    internal async Task<string> RecordAsync()
    {
        using var capture = new Capture.DesktopReader(_display.Handle);
        var latest = capture.Read(800, _area) ?? throw new TimeoutException("未收到首帧，录制无法开始。");
        var stride = _area.Width * 4;
        var lastFrame = ReadPixels(latest, stride);
        var videoProperties = VideoEncodingProperties.CreateUncompressed(MediaEncodingSubtypes.Argb32,
            (uint)_area.Width, (uint)_area.Height);
        videoProperties.FrameRate.Numerator = FramesPerSecond;
        videoProperties.FrameRate.Denominator = 1;
        var video = new VideoStreamDescriptor(videoProperties);
        var audio = new AudioStreamDescriptor(AudioEncodingProperties.CreatePcm(SampleRate, 2, 16));
        bool hasAudio = _desktopAudio || _microphone;
        var source = hasAudio ? new MediaStreamSource(video, audio) : new MediaStreamSource(video);
        source.BufferTime = TimeSpan.Zero;
        var clock = new Stopwatch();
        long startedAt = 0;
        long videoIndex = 0, audioIndex = 0;
        Exception? failure = null;
        object videoLock = new(), audioLock = new();
        using var system = _desktopAudio ? new AudioInput(new WasapiLoopbackCapture()) : null;
        using var mic = _microphone ? new AudioInput(new WasapiCapture()) : null;
        source.Starting += (_, args) => args.Request.SetActualStartPosition(TimeSpan.Zero);
        source.SampleRequested += (_, args) =>
        {
            bool isVideo = args.Request.StreamDescriptor is VideoStreamDescriptor;
            lock (isVideo ? videoLock : audioLock)
            {
                long index = isVideo ? videoIndex++ : audioIndex++;
                var timestamp = TimeSpan.FromTicks(index * TimeSpan.TicksPerSecond / FramesPerSecond);
                while (Volatile.Read(ref _stop) == 0 && timestamp > clock.Elapsed)
                    Thread.Sleep(3);
                if (failure is not null || Volatile.Read(ref _stop) != 0 &&
                    timestamp >= Stopwatch.GetElapsedTime(startedAt, Volatile.Read(ref _stopTimestamp)))
                    return;
                try
                {
                    byte[] payload;
                    if (isVideo)
                    {
                        var frame = capture.Read(0, _area);
                        if (frame is not null) lastFrame = ReadPixels(frame, stride);
                        payload = lastFrame;
                    }
                    else
                    {
                        payload = Mix(system, mic);
                    }
                    var sample = MediaStreamSample.CreateFromBuffer(payload.AsBuffer(), timestamp);
                    sample.Duration = FrameTime;
                    sample.KeyFrame = true;
                    args.Request.Sample = sample;
                }
                catch (Exception error)
                {
                    Interlocked.CompareExchange(ref failure, error, null);
                    Stop();
                }
            }
        };

        var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.Auto);
        profile.Video.Width = (uint)_area.Width;
        profile.Video.Height = (uint)_area.Height;
        profile.Video.FrameRate.Numerator = FramesPerSecond;
        profile.Video.FrameRate.Denominator = 1;
        profile.Video.Bitrate = (uint)Math.Clamp((long)_area.Width * _area.Height * 5, 1_500_000, 50_000_000);
        if (hasAudio)
        {
            profile.Audio.SampleRate = SampleRate;
            profile.Audio.ChannelCount = 2;
            profile.Audio.Bitrate = 128000;
        }
        else profile.Audio = null;

        string temporary = _output + ".tmp";
        try
        {
            using (var stream = File.Open(temporary, FileMode.CreateNew, FileAccess.ReadWrite))
            using (IRandomAccessStream target = stream.AsRandomAccessStream())
            {
                var transcoder = new MediaTranscoder { HardwareAccelerationEnabled = false };
                var prepared = await transcoder.PrepareMediaStreamSourceTranscodeAsync(source, target, profile);
                if (!prepared.CanTranscode)
                    throw new InvalidOperationException($"Windows 无法编码此录制（{prepared.FailureReason}）。");
                system?.Start();
                mic?.Start();
                startedAt = Stopwatch.GetTimestamp();
                clock.Start();
                await prepared.TranscodeAsync();
                if (videoIndex < 2)
                    throw failure ?? new InvalidOperationException("录制时间太短，未生成视频。");
                if (failure is not null) Settings.Log(failure);
            }
            File.Move(temporary, _output);
            return _output;
        }
        finally { File.Delete(temporary); }
    }

    private static byte[] ReadPixels(BitmapSource frame, int stride)
    {
        var pixels = new byte[stride * frame.PixelHeight];
        frame.CopyPixels(pixels, stride, 0);
        for (int alpha = 3; alpha < pixels.Length; alpha += 4) pixels[alpha] = 255;
        return pixels;
    }

    private static byte[] Mix(AudioInput? desktop, AudioInput? mic)
    {
        var result = new byte[SamplesPerFrame * 4];
        var first = desktop?.Read();
        var second = mic?.Read();
        for (int i = 0; i < SamplesPerFrame * 2; i++)
        {
            float sum = (first?[i] ?? 0) + (second?[i] ?? 0);
            var sample = (short)(Math.Clamp(sum, -1, 1) * short.MaxValue);
            result[i * 2] = (byte)sample;
            result[i * 2 + 1] = (byte)(sample >> 8);
        }
        return result;
    }

    private sealed class AudioInput : IDisposable
    {
        private readonly WasapiCapture _device;
        private readonly BufferedWaveProvider _buffer;
        private readonly ISampleProvider _source;
        private readonly float[] _input;
        private readonly float[] _stereo = new float[SamplesPerFrame * 2];
        private bool _started;

        internal AudioInput(WasapiCapture device)
        {
            _device = device;
            try
            {
                var format = device.WaveFormat is WaveFormatExtensible extended
                    ? extended.ToStandardWaveFormat() : device.WaveFormat;
                _buffer = new BufferedWaveProvider(format)
                {
                    BufferDuration = TimeSpan.FromSeconds(1),
                    DiscardOnBufferOverflow = true,
                    ReadFully = true
                };
                _source = _buffer.ToSampleProvider();
                if (format.SampleRate != SampleRate)
                    _source = new WdlResamplingSampleProvider(_source, SampleRate);
                _input = new float[SamplesPerFrame * _source.WaveFormat.Channels];
                _device.DataAvailable += (_, args) => _buffer.AddSamples(args.Buffer, 0, args.BytesRecorded);
            }
            catch { device.Dispose(); throw; }
        }

        internal void Start()
        {
            _device.StartRecording();
            _started = true;
        }

        internal float[] Read()
        {
            Array.Clear(_input);
            _source.Read(_input, 0, _input.Length);
            int channels = _source.WaveFormat.Channels;
            for (int i = 0; i < SamplesPerFrame; i++)
            {
                _stereo[i * 2] = _input[i * channels];
                _stereo[i * 2 + 1] = _input[i * channels + Math.Min(1, channels - 1)];
            }
            return _stereo;
        }

        public void Dispose()
        {
            if (_started) _device.StopRecording();
            _device.Dispose();
        }
    }
}
