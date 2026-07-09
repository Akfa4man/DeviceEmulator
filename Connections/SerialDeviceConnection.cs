using System.IO.Ports;
using System.Text;
using DeviceEmulator.Models;
using DeviceEmulator.Services;

namespace DeviceEmulator.Connections;

public sealed class SerialDeviceConnection : IDeviceConnection
{
    private readonly DeviceConfig _config;
    private readonly SessionLogger _logger;
    private readonly string _transportName;
    private readonly object _writeLock = new();
    private SerialPort? _requestPort;
    private SerialPort? _responsePort;
    private bool _stopping;

    public SerialDeviceConnection(DeviceConfig config, SessionLogger logger, string transportName)
    {
        _config = config;
        _logger = logger;
        _transportName = transportName;
    }

    public Task StartAsync()
    {
        try
        {
            _stopping = false;
            var requestEndpoint = EndpointParser.ParseSerialEndpoint(_config.RequestEndpoint);
            _requestPort = CreatePort(requestEndpoint);
            _requestPort.DataReceived += OnDataReceived;
            _requestPort.Open();

            if (_config.UseSeparateResponseEndpoint)
            {
                var responseEndpoint = EndpointParser.ParseSerialEndpoint(_config.ResponseEndpoint);
                _responsePort = SameSerialEndpoint(requestEndpoint, responseEndpoint)
                    ? _requestPort
                    : CreatePort(responseEndpoint);

                if (!ReferenceEquals(_responsePort, _requestPort))
                {
                    _responsePort.Open();
                }
            }
            else
            {
                _responsePort = _requestPort;
            }

            _logger.Log(
                LogCategory.ConnectionInfo,
                $"{_transportName}: порт {_config.RequestEndpoint} открыт.",
                _config.Id,
                _config.Name);

            return Task.CompletedTask;
        }
        catch
        {
            CloseOpenPorts();
            throw;
        }
    }

    public Task StopAsync()
    {
        if (_requestPort is null && _responsePort is null)
        {
            return Task.CompletedTask;
        }

        _stopping = true;
        CloseOpenPorts();

        _logger.Log(
            LogCategory.ConnectionInfo,
            $"{_transportName}: соединение остановлено.",
            _config.Id,
            _config.Name);

        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }

    private void OnDataReceived(object sender, SerialDataReceivedEventArgs e)
    {
        if (_stopping || sender is not SerialPort port)
        {
            return;
        }

        try
        {
            var bytesToRead = port.BytesToRead;
            if (bytesToRead <= 0)
            {
                return;
            }

            var buffer = new byte[bytesToRead];
            var read = port.Read(buffer, 0, buffer.Length);
            if (read <= 0)
            {
                return;
            }

            var requestText = Encoding.UTF8.GetString(buffer, 0, read);
            _logger.Log(
                LogCategory.ConnectionInfo,
                $"{_transportName}: получено {read} байт: {requestText}",
                _config.Id,
                _config.Name);

            if (!ResponseTableMatcher.TryGetResponse(_config, requestText, out var responseText))
            {
                _logger.Log(
                    LogCategory.ConnectionInfo,
                    $"{_transportName}: ответ для запроса не найден, отправка пропущена.",
                    _config.Id,
                    _config.Name);
                return;
            }

            var responseBytes = Encoding.UTF8.GetBytes(responseText);
            lock (_writeLock)
            {
                var targetPort = _responsePort ?? _requestPort;
                if (targetPort is null || !targetPort.IsOpen)
                {
                    throw new InvalidOperationException("Порт ответа закрыт.");
                }

                targetPort.Write(responseBytes, 0, responseBytes.Length);
            }

            _logger.Log(
                LogCategory.ConnectionInfo,
                $"{_transportName}: отправлено {responseBytes.Length} байт.",
                _config.Id,
                _config.Name);
        }
        catch (Exception ex)
        {
            if (!_stopping)
            {
                _logger.Log(
                    LogCategory.ConnectionError,
                    $"{_transportName}: ошибка обмена: {ex.Message}",
                    _config.Id,
                    _config.Name);
            }
        }
    }

    private SerialPort CreatePort(SerialEndpoint endpoint)
    {
        return new SerialPort(endpoint.PortName, endpoint.BaudRate)
        {
            Encoding = Encoding.UTF8,
            DataBits = _config.SerialDataBits,
            Parity = _config.SerialParity,
            StopBits = _config.SerialStopBits,
            ReadTimeout = 500,
            WriteTimeout = 500,
            DtrEnable = true,
            RtsEnable = true
        };
    }

    private void CloseOpenPorts()
    {
        if (_requestPort is not null)
        {
            _requestPort.DataReceived -= OnDataReceived;
        }

        ClosePort(_responsePort, skipIfSameAs: _requestPort);
        ClosePort(_requestPort, skipIfSameAs: null);

        _responsePort = null;
        _requestPort = null;
    }

    private static bool SameSerialEndpoint(SerialEndpoint left, SerialEndpoint right)
    {
        return string.Equals(left.PortName, right.PortName, StringComparison.OrdinalIgnoreCase)
            && left.BaudRate == right.BaudRate;
    }

    private static void ClosePort(SerialPort? port, SerialPort? skipIfSameAs)
    {
        if (port is null || ReferenceEquals(port, skipIfSameAs))
        {
            return;
        }

        try
        {
            if (port.IsOpen)
            {
                port.Close();
            }
        }
        finally
        {
            port.Dispose();
        }
    }
}
