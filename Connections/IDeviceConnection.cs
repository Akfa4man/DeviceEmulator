using DeviceEmulator.Models;

namespace DeviceEmulator.Connections;

public interface IDeviceConnection : IAsyncDisposable
{
    Task StartAsync();

    Task StopAsync();

    void UpdateResponseTable(IEnumerable<ResponseTableEntry> responseTable);
}
