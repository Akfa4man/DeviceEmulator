using DeviceEmulator.Connections;
using DeviceEmulator.Models;

namespace DeviceEmulator.Services;

public static class DeviceConnectionFactory
{
    public static IDeviceConnection Create(DeviceConfig config, SessionLogger logger)
    {
        return config.Type switch
        {
            DeviceConnectionType.Tcp => new TcpDeviceConnection(config.Clone(), logger),
            DeviceConnectionType.Udp => new UdpDeviceConnection(config.Clone(), logger),
            DeviceConnectionType.Com => new SerialDeviceConnection(config.Clone(), logger, "COM"),
            DeviceConnectionType.Usb => new SerialDeviceConnection(config.Clone(), logger, "USB"),
            _ => throw new NotSupportedException($"Тип соединения {config.Type} не поддерживается.")
        };
    }
}
