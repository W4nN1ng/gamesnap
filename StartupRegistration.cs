using Microsoft.Win32;

namespace GameSnap;

internal static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string EntryName = "GameSnap";

    internal static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(EntryName) is string { Length: > 0 };
    }

    internal static void SetEnabled(bool enabled)
    {
        if (!enabled)
        {
            using var existing = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            existing?.DeleteValue(EntryName, throwOnMissingValue: false);
            return;
        }

        var command = CurrentCommand();
        if (command.Length > 260)
            throw new InvalidOperationException("GameSnap 的路径过长，请移到较短的路径后再开启自启。");

        using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true)
            ?? throw new InvalidOperationException("无法写入当前账户的启动项。");
        key.SetValue(EntryName, command, RegistryValueKind.String);
    }

    internal static void RemoveCurrentExecutable()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        if (key?.GetValue(EntryName) is string existing && existing.Equals(CurrentCommand(), StringComparison.OrdinalIgnoreCase))
            key.DeleteValue(EntryName, throwOnMissingValue: false);
    }

    private static string CurrentCommand()
    {
        var executable = Environment.ProcessPath
            ?? throw new InvalidOperationException("无法确定 GameSnap 的程序位置。");
        if (!Path.GetFileName(executable).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            return $"\"{executable}\" --tray";

        var assembly = Path.Combine(AppContext.BaseDirectory, typeof(StartupRegistration).Assembly.GetName().Name + ".dll");
        return $"\"{executable}\" \"{assembly}\" --tray";
    }
}
