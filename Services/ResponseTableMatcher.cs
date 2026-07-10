using DeviceEmulator.Models;

namespace DeviceEmulator.Services;

public static class ResponseTableMatcher
{
    public static string GetResponse(DeviceConfig config, string requestText)
    {
        foreach (var entry in config.ResponseTable)
        {
            if (string.Equals(entry.RequestText ?? string.Empty, requestText, StringComparison.Ordinal))
            {
                return entry.ResponseText ?? string.Empty;
            }
        }

        return string.Empty;
    }
}
