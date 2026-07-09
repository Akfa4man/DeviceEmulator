namespace DeviceEmulator.Models;

public sealed class LogEntry
{
    public DateTime Timestamp { get; init; } = DateTime.Now;

    public LogCategory Category { get; init; }

    public Guid? DeviceId { get; init; }

    public string DeviceName { get; init; } = string.Empty;

    public string Message { get; init; } = string.Empty;
}
