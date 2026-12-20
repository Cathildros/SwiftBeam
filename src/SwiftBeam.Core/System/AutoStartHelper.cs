using Microsoft.Win32;

namespace SwiftBeam.Core.SystemIntegration;

/// <summary>
/// Configures launching SwiftBeam minimized to tray at user sign-in on Windows (HKCU Run key via
/// managed Registry API) and Linux (~/.config/autostart/swiftbeam.desktop).
/// </summary>
public static class AutoStartHelper
{
    private const string WindowsRunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppEntryName = "SwiftBeam";

    public static bool TrySetAutoStart(bool enabled, string? executablePath = null)
    {
        string exe = executablePath ?? Environment.ProcessPath ?? AppContext.BaseDirectory;

        if (OperatingSystem.IsWindows())
            return SetWindowsAutoStart(enabled, exe);

        if (OperatingSystem.IsLinux())
            return SetLinuxAutoStart(enabled, exe);

        return false;
    }

    private static bool SetWindowsAutoStart(bool enabled, string exePath)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            using RegistryKey? key = Registry.CurrentUser.CreateSubKey(WindowsRunSubKey, writable: true);
            if (key is null)
                return false;

            if (enabled)
            {
                key.SetValue(AppEntryName, $"\"{exePath}\" --minimized", RegistryValueKind.String);
                return true;
            }

            key.DeleteValue(AppEntryName, throwOnMissingValue: false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool SetLinuxAutoStart(bool enabled, string exePath)
    {
        try
        {
            string? configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (string.IsNullOrWhiteSpace(configHome))
                configHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");

            string autostartDir = Path.Combine(configHome, "autostart");
            string desktopPath = Path.Combine(autostartDir, "swiftbeam.desktop");

            if (!enabled)
            {
                if (File.Exists(desktopPath)) File.Delete(desktopPath);
                return true;
            }

            Directory.CreateDirectory(autostartDir);
            string execQuoted = exePath.Contains(' ') ? $"\"{exePath}\"" : exePath;
            string content =
                "[Desktop Entry]\n" +
                "Type=Application\n" +
                "Name=SwiftBeam\n" +
                "Comment=Fast cross-platform parallel file transfer\n" +
                $"Exec={execQuoted} --minimized\n" +
                "Icon=swiftbeam\n" +
                "Terminal=false\n" +
                "X-GNOME-Autostart-enabled=true\n";

            File.WriteAllText(desktopPath, content);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
