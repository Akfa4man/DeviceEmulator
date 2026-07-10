using System.IO.Ports;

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

    public string VirtualSerialRequestCncName { get; set; } = string.Empty;

    public string VirtualSerialPeerCncName { get; set; } = string.Empty;

    public int SerialDataBits { get; set; } = 8;

    public Parity SerialParity { get; set; } = Parity.None;

    public StopBits SerialStopBits { get; set; } = StopBits.One;

    public List<ResponseTableEntry> ResponseTable { get; set; } = [];

    public string ResponseText { get; set; } = string.Empty;

    public void UpdateResponseTable(IEnumerable<ResponseTableEntry> responseTable)
    {
        ResponseTable = responseTable.Select(entry => entry.Clone()).ToList();
        ResponseText = ResponseTable.FirstOrDefault(row => string.IsNullOrEmpty(row.RequestText))?.ResponseText ?? string.Empty;
    }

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
            VirtualSerialRequestCncName = VirtualSerialRequestCncName,
            VirtualSerialPeerCncName = VirtualSerialPeerCncName,
            SerialDataBits = SerialDataBits,
            SerialParity = SerialParity,
            SerialStopBits = SerialStopBits,
            ResponseTable = ResponseTable.Select(entry => entry.Clone()).ToList(),
            ResponseText = ResponseText
        };
    }
}
