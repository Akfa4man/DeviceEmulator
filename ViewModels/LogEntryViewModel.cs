using DeviceEmulator.Models;
using DeviceEmulator.Services;

namespace DeviceEmulator.ViewModels;

public sealed class LogEntryViewModel
{
    private readonly LogEntry _entry;

    public LogEntryViewModel(LogEntry entry)
    {
        _entry = entry;
    }

    public LogCategory Category => _entry.Category;

    public Guid? DeviceId => _entry.DeviceId;

    public string DisplayText
    {
        get
        {
            var device = string.IsNullOrWhiteSpace(_entry.DeviceName) ? "-" : _entry.DeviceName;
            return $"{_entry.Timestamp:HH:mm:ss.fff} [{SessionLogger.GetCategoryDisplayName(_entry.Category)}] [{device}] {_entry.Message}";
        }
    }
}
