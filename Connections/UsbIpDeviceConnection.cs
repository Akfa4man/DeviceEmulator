using DeviceEmulator.Models;
using DeviceEmulator.Services;

namespace DeviceEmulator.Connections;

public sealed class UsbIpDeviceConnection : IDeviceConnection
{
    private readonly DeviceConfig _config;
    private readonly SessionLogger _logger;
    private readonly object _lifecycleLock = new();
    private UsbIpExportedDevice? _device;
    private int? _attachedPort;
    private bool _started;

    public UsbIpDeviceConnection(DeviceConfig config, SessionLogger logger)
    {
        _config = config;
        _logger = logger;
    }

    public void UpdateResponseTable(IEnumerable<ResponseTableEntry> responseTable)
    {
        _config.UpdateResponseTable(responseTable);
        _device?.UpdateResponseTable(responseTable);
    }

    public async Task StartAsync()
    {
        UsbIpExportedDevice device;

        lock (_lifecycleLock)
        {
            if (_started)
            {
                return;
            }

            _started = true;
        }

        try
        {
            device = await UsbIpServer.Shared.RegisterAsync(_config, _logger);
            _device = device;

            _logger.Log(
                LogCategory.ConnectionInfo,
                $"USB/IP: устройство {UsbDeviceIdentity.Format(_config.UsbVendorId, _config.UsbProductId)} экспортировано как busid {device.BusId}; bulk OUT=0x01, IN=0x81.",
                _config.Id,
                _config.Name);

            _attachedPort = await UsbIpClient.AttachAsync(device.BusId, _logger, _config);

            _logger.Log(
                LogCategory.ConnectionInfo,
                _attachedPort is null
                    ? "USB/IP: устройство экспортировано, но номер порта USBip не определён."
                    : $"USB/IP: устройство подключено к USBip 3.x Emulated Host Controller, порт {_attachedPort.Value}.",
                _config.Id,
                _config.Name);
        }
        catch
        {
            if (_device is not null)
            {
                await UsbIpServer.Shared.UnregisterAsync(_device);
                _device = null;
            }

            lock (_lifecycleLock)
            {
                _started = false;
            }

            throw;
        }
    }

    public async Task StopAsync()
    {
        UsbIpExportedDevice? device;
        int? attachedPort;

        lock (_lifecycleLock)
        {
            if (!_started)
            {
                return;
            }

            device = _device;
            attachedPort = _attachedPort;
            _device = null;
            _attachedPort = null;
            _started = false;
        }

        if (attachedPort is not null)
        {
            await UsbIpClient.DetachAsync(attachedPort.Value, _logger, _config);
        }

        if (device is not null)
        {
            await UsbIpServer.Shared.UnregisterAsync(device);
        }

        _logger.Log(
            LogCategory.ConnectionInfo,
            "USB/IP: устройство отключено.",
            _config.Id,
            _config.Name);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }
}
