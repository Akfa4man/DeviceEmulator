using System.IO;

namespace DeviceEmulator.Services;

public static class AppPaths
{
    public static string RootDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DeviceEmulator");

    public static string LogsDirectory { get; } = Path.Combine(RootDirectory, "Logs");

    public static string ConfigFile { get; } = Path.Combine(RootDirectory, "devices.json");

    public static void EnsureCreated()
    {
        Directory.CreateDirectory(RootDirectory);
        Directory.CreateDirectory(LogsDirectory);
    }
}
