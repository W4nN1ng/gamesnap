using System.Diagnostics;
using System.Text.Json;

namespace GameSnap;

internal sealed class Settings
{
    private static readonly string DataFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameSnap");
    private static readonly string SettingsPath = Path.Combine(DataFolder, "settings.json");

    public string Album { get; set; } = Path.Combine(Native.PicturesFolder(), "GameSnap");
    public string QuickKey { get; set; } = "F10";
    public bool AllMonitors { get; set; }
    public bool CopySnips { get; set; } = true;
    public bool SaveSnips { get; set; } = true;
    public bool DesktopAudio { get; set; } = true;
    public bool Microphone { get; set; }
    public bool StartInTray { get; set; }

    internal static Settings Load()
    {
        try
        {
            var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsPath));
            if (settings is not null && !string.IsNullOrWhiteSpace(settings.Album)) return settings;
        }
        catch (IOException) { }
        catch (JsonException) { }
        catch (UnauthorizedAccessException) { }
        return new Settings();
    }

    internal void Save()
    {
        Directory.CreateDirectory(DataFolder);
        var temporaryPath = SettingsPath + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporaryPath, SettingsPath, true);
    }

    internal string NewAlbumPath(string extension)
    {
        Directory.CreateDirectory(Album);
        return Path.Combine(Album, $"GameSnap_{DateTime.Now:yyyy-MM-dd_HH-mm-ss_ffff}_{Guid.NewGuid().ToString("N")[..4]}{extension}");
    }

    internal static void WriteImage(BitmapSource image, string path)
    {
        BitmapEncoder encoder = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => new JpegBitmapEncoder { QualityLevel = 95 },
            ".bmp" => new BmpBitmapEncoder(),
            ".gif" => new GifBitmapEncoder(),
            _ => new PngBitmapEncoder()
        };
        encoder.Frames.Add(BitmapFrame.Create(image));
        var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.Open(temporaryPath, FileMode.CreateNew, FileAccess.Write))
                encoder.Save(stream);
            File.Move(temporaryPath, path, true);
        }
        finally { File.Delete(temporaryPath); }
    }

    internal static BitmapSource ReadImage(string path, int decodeWidth = 0)
    {
        using var stream = File.OpenRead(path);
        var image = new BitmapImage();
        image.BeginInit();
        image.StreamSource = stream;
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.DecodePixelWidth = decodeWidth;
        image.EndInit();
        image.Freeze();
        return image;
    }

    internal static void Log(Exception error)
    {
        try
        {
            Directory.CreateDirectory(DataFolder);
            var path = Path.Combine(DataFolder, "last-error.log");
            File.WriteAllText(path, $"{DateTime.Now:O}{Environment.NewLine}{error}");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static void Open(string path, string? verb = null) =>
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, Verb = verb ?? "" });
}
