using System.IO;
using DeviceEmulator.Models;

namespace DeviceEmulator.Services;

public sealed class SessionLogger : IDisposable
{
    private readonly object _fileLock = new();
    private readonly Dictionary<LogCategory, string> _categoryFiles;
    private bool _disposed;

    public SessionLogger()
    {
        AppPaths.EnsureCreated();

        SessionDirectory = Path.Combine(AppPaths.LogsDirectory, DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss"));
        Directory.CreateDirectory(SessionDirectory);

        AllLogFile = Path.Combine(SessionDirectory, "all.log");
        _categoryFiles = new Dictionary<LogCategory, string>
        {
            [LogCategory.ProgramError] = Path.Combine(SessionDirectory, "program_errors.log"),
            [LogCategory.ConnectionError] = Path.Combine(SessionDirectory, "connection_errors.log"),
            [LogCategory.ProgramInfo] = Path.Combine(SessionDirectory, "program_info.log"),
            [LogCategory.ConnectionInfo] = Path.Combine(SessionDirectory, "connection_info.log")
        };

        File.WriteAllText(AllLogFile, string.Empty);
        foreach (var file in _categoryFiles.Values)
        {
            File.WriteAllText(file, string.Empty);
        }
    }

    public event EventHandler<LogEntry>? EntryLogged;

    public string SessionDirectory { get; }

    public string AllLogFile { get; }

    public void Log(LogCategory category, string message, Guid? deviceId = null, string deviceName = "")
    {
        if (_disposed)
        {
            return;
        }

        var entry = new LogEntry
        {
            Timestamp = DateTime.Now,
            Category = category,
            DeviceId = deviceId,
            DeviceName = deviceName,
            Message = message
        };

        var line = FormatForFile(entry);

        lock (_fileLock)
        {
            File.AppendAllText(AllLogFile, line + Environment.NewLine);
            File.AppendAllText(_categoryFiles[category], line + Environment.NewLine);
        }

        EntryLogged?.Invoke(this, entry);
    }

    public static string GetCategoryDisplayName(LogCategory category)
    {
        return category switch
        {
            LogCategory.ProgramError => "Ошибка программы",
            LogCategory.ConnectionError => "Ошибка соединения",
            LogCategory.ProgramInfo => "Информация программы",
            LogCategory.ConnectionInfo => "Информация соединения",
            _ => category.ToString()
        };
    }

    public void Dispose()
    {
        _disposed = true;
    }

    private static string FormatForFile(LogEntry entry)
    {
        var device = string.IsNullOrWhiteSpace(entry.DeviceName) ? "-" : entry.DeviceName;
        var message = entry.Message.ReplaceLineEndings("\\n");
        return $"{entry.Timestamp:yyyy-MM-dd HH:mm:ss.fff}\t{GetCategoryDisplayName(entry.Category)}\t{device}\t{message}";
    }
}
