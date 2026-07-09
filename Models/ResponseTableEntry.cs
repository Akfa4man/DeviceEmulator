namespace DeviceEmulator.Models;

public sealed class ResponseTableEntry
{
    public string RequestText { get; set; } = string.Empty;

    public string ResponseText { get; set; } = string.Empty;

    public ResponseTableEntry Clone()
    {
        return new ResponseTableEntry
        {
            RequestText = RequestText ?? string.Empty,
            ResponseText = ResponseText ?? string.Empty
        };
    }
}
