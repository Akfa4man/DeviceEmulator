namespace DeviceEmulator.Models;

public sealed class DeviceConfig
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = string.Empty;

    public DeviceConnectionType Type { get; set; } = DeviceConnectionType.Tcp;

    public string RequestEndpoint { get; set; } = string.Empty;

    public bool UseSeparateResponseEndpoint { get; set; }

    public string ResponseEndpoint { get; set; } = string.Empty;

    public bool CreateVirtualSerialPair { get; set; }

    public string VirtualSerialPeerEndpoint { get; set; } = string.Empty;

    public string ResponseText { get; set; } = string.Empty;

    public DeviceConfig Clone()
    {
        return new DeviceConfig
        {
            Id = Id,
            Name = Name,
            Type = Type,
            RequestEndpoint = RequestEndpoint,
            UseSeparateResponseEndpoint = UseSeparateResponseEndpoint,
            ResponseEndpoint = ResponseEndpoint,
            CreateVirtualSerialPair = CreateVirtualSerialPair,
            VirtualSerialPeerEndpoint = VirtualSerialPeerEndpoint,
            ResponseText = ResponseText
        };
    }
}
