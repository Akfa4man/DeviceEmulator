using DeviceEmulator.Models;

namespace DeviceEmulator.Services;

public static class ResponseTableMatcher
{
    public static string GetResponse(DeviceConfig config, string requestText)
    {
        var requests = requestText
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var response = new System.Text.StringBuilder();

        foreach (string request in requests)
        {
            foreach (var entry in config.ResponseTable)
            {
                if (string.Equals(
                    (entry.RequestText ?? string.Empty).TrimEnd('\r', '\n'),
                    request,
                    StringComparison.Ordinal))
                {
                    response.Append(DecodeEscapes(entry.ResponseText ?? string.Empty));
                    break;
                }
            }
        }

        return response.ToString();
    }

    private static string DecodeEscapes(string value)
    {
        var result = new System.Text.StringBuilder(value.Length);
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] != '\\' || index + 1 >= value.Length)
            {
                result.Append(value[index]);
                continue;
            }

            result.Append(value[++index] switch
            {
                'r' => '\r',
                'n' => '\n',
                't' => '\t',
                '\\' => '\\',
                var character => character,
            });
        }

        return result.ToString();
    }
}
