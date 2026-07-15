using System.Globalization;

namespace DeviceEmulator.Services;

public static class UsbDeviceIdentity
{
    public static string Format(ushort vendorId, ushort productId)
    {
        return $"VID_{vendorId:X4}&PID_{productId:X4}";
    }

    public static ushort Parse(string value, string fieldName)
    {
        var text = value.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            text = text[2..];
        }

        if (text.Length is < 1 or > 4
            || !ushort.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var result)
            || result == 0)
        {
            throw new InvalidOperationException($"{fieldName} должен быть HEX-числом от 0001 до FFFF.");
        }

        return result;
    }
}
