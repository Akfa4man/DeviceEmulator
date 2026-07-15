using System.Net;
using System.Net.Sockets;
using DeviceEmulator.Models;

namespace DeviceEmulator.Services;

public static class NetworkEndpointPreflight
{
    public static void EnsureCanOpenRequestEndpoint(DeviceConnectionType type, string requestEndpoint)
    {
        EnsureCanOpenEndpoints(type, requestEndpoint, useSeparateResponseEndpoint: false, responseEndpoint: string.Empty);
    }

    public static void EnsureCanOpenEndpoints(
        DeviceConnectionType type,
        string requestEndpoint,
        bool useSeparateResponseEndpoint,
        string responseEndpoint)
    {
        if (type is not (DeviceConnectionType.Tcp or DeviceConnectionType.Udp))
        {
            return;
        }

        EnsureCanOpenEndpoint(type, EndpointParser.ParseLocalNetworkEndpoint(requestEndpoint));

        if (useSeparateResponseEndpoint)
        {
            EnsureCanOpenEndpoint(type, EndpointParser.ParseLocalNetworkEndpoint(responseEndpoint));
        }
    }

    private static void EnsureCanOpenEndpoint(DeviceConnectionType type, IPEndPoint endpoint)
    {
        try
        {
            if (type == DeviceConnectionType.Tcp)
            {
                EnsureTcpCanListen(endpoint);
            }
            else
            {
                EnsureUdpCanBind(endpoint);
            }
        }
        catch (SocketException ex)
        {
            throw new InvalidOperationException(CreateErrorMessage(type, endpoint, ex), ex);
        }
    }

    private static void EnsureTcpCanListen(IPEndPoint endpoint)
    {
        var listener = new TcpListener(endpoint);
        listener.Server.ExclusiveAddressUse = true;

        try
        {
            listener.Start();
        }
        finally
        {
            listener.Stop();
        }
    }

    private static void EnsureUdpCanBind(IPEndPoint endpoint)
    {
        using var socket = new Socket(endpoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp)
        {
            ExclusiveAddressUse = true
        };

        socket.Bind(endpoint);
    }

    private static string CreateErrorMessage(DeviceConnectionType type, IPEndPoint endpoint, SocketException exception)
    {
        var transport = type == DeviceConnectionType.Tcp ? "TCP" : "UDP";
        return exception.SocketErrorCode switch
        {
            SocketError.AddressAlreadyInUse =>
                $"{transport}: адрес {endpoint.Address}:{endpoint.Port} уже занят. " +
                "Остановите другое соединение на этом адресе и порту или выберите другой порт.",
            SocketError.AddressNotAvailable =>
                $"{transport}: адрес {endpoint.Address} не назначен этому компьютеру.",
            SocketError.AccessDenied =>
                $"{transport}: нет доступа к адресу {endpoint.Address}:{endpoint.Port}. " +
                "Запустите программу с нужными правами или выберите другой порт.",
            _ =>
                $"{transport}: не удалось открыть {endpoint.Address}:{endpoint.Port}: {exception.Message}"
        };
    }
}
