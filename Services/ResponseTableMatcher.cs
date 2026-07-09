using DeviceEmulator.Models;

namespace DeviceEmulator.Services;

public static class ResponseTableMatcher
{
    public static bool TryGetResponse(DeviceConfig config, string requestText, out string responseText)
    {
        foreach (var entry in config.ResponseTable)
        {
            if (string.Equals(entry.RequestText ?? string.Empty, requestText, StringComparison.Ordinal))
            {
                responseText = entry.ResponseText ?? string.Empty;
                return true;
            }
        }

        foreach (var entry in config.ResponseTable)
        {
            if (string.IsNullOrEmpty(entry.RequestText))
            {
                responseText = entry.ResponseText ?? string.Empty;
                return true;
            }
        }

        if (!string.IsNullOrEmpty(config.ResponseText))
        {
            responseText = config.ResponseText;
            return true;
        }

        responseText = string.Empty;
        return false;
    }
}
