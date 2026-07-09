using System.Globalization;
using System.Net;

namespace DeviceEmulator.Services;

public readonly record struct SerialEndpoint(string PortName, int BaudRate);

public static class EndpointParser
{
    private const int DefaultBaudRate = 9600;

    public static int ParseLocalPort(string endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            throw new FormatException("Порт не указан.");
        }

        var trimmed = endpoint.Trim();

        if (int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var directPort))
        {
            return ValidatePort(directPort);
        }

        var lastColonIndex = trimmed.LastIndexOf(':');
        if (lastColonIndex >= 0 && lastColonIndex < trimmed.Length - 1)
        {
            var portText = trimmed[(lastColonIndex + 1)..];
            if (int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var port))
            {
                return ValidatePort(port);
            }
        }

        throw new FormatException("Для TCP/UDP укажите порт, например 5000, или адрес с портом, например 127.0.0.1:5000.");
    }

    public static IPEndPoint ParseLocalNetworkEndpoint(string endpoint)
    {
        return ParseNetworkEndpoint(endpoint, "0.0.0.0");
    }

    public static IPEndPoint ParseNetworkEndpoint(string endpoint, string defaultHost = "127.0.0.1")
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            throw new FormatException("Адрес ответа не указан.");
        }

        var trimmed = endpoint.Trim();
        string host;
        string portText;

        if (int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            host = defaultHost;
            portText = trimmed;
        }
        else
        {
            var lastColonIndex = trimmed.LastIndexOf(':');
            if (lastColonIndex <= 0 || lastColonIndex == trimmed.Length - 1)
            {
                throw new FormatException("Адрес ответа должен быть в формате host:port, например 127.0.0.1:6000.");
            }

            host = trimmed[..lastColonIndex].Trim();
            portText = trimmed[(lastColonIndex + 1)..].Trim();
        }

        if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var port))
        {
            throw new FormatException("Порт ответа должен быть числом.");
        }

        port = ValidatePort(port);

        IPAddress address;
        if (IPAddress.TryParse(host, out var parsedAddress))
        {
            address = parsedAddress;
        }
        else
        {
            var addresses = Dns.GetHostAddresses(host);
            address = addresses.FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                ?? addresses.FirstOrDefault()
                ?? throw new FormatException($"Не удалось определить IP-адрес для {host}.");
        }

        return new IPEndPoint(address, port);
    }

    public static SerialEndpoint ParseSerialEndpoint(string endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            throw new FormatException("COM/USB порт не указан.");
        }

        var parts = endpoint.Trim()
            .Split([';', ',', ':'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length == 0)
        {
            throw new FormatException("COM/USB порт не указан.");
        }

        var portName = parts[0];
        var baudRate = DefaultBaudRate;

        if (parts.Length > 1 && !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out baudRate))
        {
            throw new FormatException("Скорость COM/USB порта должна быть числом, например COM3:9600.");
        }

        return new SerialEndpoint(portName, baudRate);
    }

    private static int ValidatePort(int port)
    {
        if (port is < IPEndPoint.MinPort or > IPEndPoint.MaxPort)
        {
            throw new FormatException($"Порт должен быть в диапазоне {IPEndPoint.MinPort}-{IPEndPoint.MaxPort}.");
        }

        return port;
    }
}
