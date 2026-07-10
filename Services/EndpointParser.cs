using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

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
        var parsedEndpoint = ParseNetworkEndpoint(endpoint, "0.0.0.0");
        ValidateLocalBindAddress(parsedEndpoint.Address);
        return parsedEndpoint;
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
            address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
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

    private static void ValidateLocalBindAddress(IPAddress address)
    {
        if (IPAddress.Any.Equals(address) || IPAddress.IPv6Any.Equals(address))
        {
            return;
        }

        var localAddresses = GetLocalBindAddresses().ToArray();
        if (localAddresses.Contains(address))
        {
            return;
        }

        if (address.IsIPv4MappedToIPv6 && localAddresses.Contains(address.MapToIPv4()))
        {
            return;
        }

        var availableAddresses = localAddresses
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
            .Select(a => a.ToString())
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

        var availableText = availableAddresses.Length > 0
            ? string.Join(", ", availableAddresses)
            : "локальные IPv4-адреса не найдены";

        throw new InvalidOperationException(
            $"IP {address} не назначен этому компьютеру. " +
            $"Укажите 0.0.0.0 для прослушивания всех интерфейсов или один из локальных IPv4-адресов: {availableText}.");
    }

    private static IEnumerable<IPAddress> GetLocalBindAddresses()
    {
        yield return IPAddress.Loopback;
        yield return IPAddress.IPv6Loopback;

        foreach (var networkInterface in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (networkInterface.OperationalStatus != OperationalStatus.Up)
            {
                continue;
            }

            var properties = networkInterface.GetIPProperties();
            foreach (var unicastAddress in properties.UnicastAddresses)
            {
                if (unicastAddress.DuplicateAddressDetectionState is
                    DuplicateAddressDetectionState.Duplicate or
                    DuplicateAddressDetectionState.Invalid or
                    DuplicateAddressDetectionState.Tentative)
                {
                    continue;
                }

                yield return unicastAddress.Address;
            }
        }
    }
}
