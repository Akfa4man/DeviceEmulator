namespace DeviceEmulator.Connections;

public interface IDeviceConnection : IAsyncDisposable
{
    Task StartAsync();

    Task StopAsync();
}
