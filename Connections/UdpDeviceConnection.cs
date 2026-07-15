using System.Net;
using System.Net.Sockets;
using System.Text;
using DeviceEmulator.Models;
using DeviceEmulator.Services;

namespace DeviceEmulator.Connections;

public sealed class UdpDeviceConnection : IDeviceConnection
{
    private readonly DeviceConfig _config;
    private readonly SessionLogger _logger;
    private CancellationTokenSource? _cts;
    private UdpClient? _listener;
    private UdpClient? _sender;
    private Task? _receiveLoopTask;

    public UdpDeviceConnection(DeviceConfig config, SessionLogger logger)
    {
        _config = config;
        _logger = logger;
    }

    public void UpdateResponseTable(IEnumerable<ResponseTableEntry> responseTable)
    {
        _config.UpdateResponseTable(responseTable);
    }

    public Task StartAsync()
    {
        var endpoint = EndpointParser.ParseLocalNetworkEndpoint(_config.RequestEndpoint);
        var responseEndpoint = _config.UseSeparateResponseEndpoint
            ? EndpointParser.ParseLocalNetworkEndpoint(_config.ResponseEndpoint)
            : (IPEndPoint?)null;
        var listener = new UdpClient(endpoint.AddressFamily);
        UdpClient? sender = null;

        try
        {
            listener.Client.ExclusiveAddressUse = true;
            listener.Client.Bind(endpoint);

            if (responseEndpoint is not null)
            {
                sender = new UdpClient(responseEndpoint.AddressFamily);
                sender.Client.ExclusiveAddressUse = true;
                sender.Client.Bind(responseEndpoint);
            }
        }
        catch
        {
            sender?.Dispose();
            listener.Dispose();
            throw;
        }

        _cts = new CancellationTokenSource();
        _listener = listener;
        _sender = sender;
        _receiveLoopTask = Task.Run(() => ReceiveLoopAsync(_cts.Token));

        var message = responseEndpoint is null
            ? $"UDP: прослушивание {endpoint} запущено."
            : $"UDP: прослушивание входа {endpoint} и порт ответа {responseEndpoint} запущены.";

        _logger.Log(
            LogCategory.ConnectionInfo,
            message,
            _config.Id,
            _config.Name);

        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        if (_cts is null && _listener is null && _receiveLoopTask is null)
        {
            return;
        }

        _cts?.Cancel();
        _listener?.Close();
        _sender?.Close();

        if (_receiveLoopTask is not null)
        {
            await AwaitWithoutThrowingAsync(_receiveLoopTask);
        }

        _listener?.Dispose();
        _sender?.Dispose();
        _cts?.Dispose();

        _listener = null;
        _sender = null;
        _cts = null;
        _receiveLoopTask = null;

        _logger.Log(
            LogCategory.ConnectionInfo,
            "UDP: соединение остановлено.",
            _config.Id,
            _config.Name);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }

    private async Task ReceiveLoopAsync(CancellationToken token)
    {
        if (_listener is null)
        {
            return;
        }

        while (!token.IsCancellationRequested)
        {
            try
            {
                var result = await _listener.ReceiveAsync(token);
                var requestText = Encoding.UTF8.GetString(result.Buffer);

                _logger.Log(
                    LogCategory.ConnectionInfo,
                    $"UDP: от {result.RemoteEndPoint} получено {result.Buffer.Length} байт: {requestText}",
                    _config.Id,
                    _config.Name);

                var responseBytes = Encoding.UTF8.GetBytes(ResponseTableMatcher.GetResponse(_config, requestText));

                if (_config.UseSeparateResponseEndpoint)
                {
                    if (_sender is null)
                    {
                        throw new InvalidOperationException("UDP: порт ответа не открыт.");
                    }

                    await _sender.SendAsync(responseBytes, responseBytes.Length, result.RemoteEndPoint);
                }
                else
                {
                    await _listener.SendAsync(responseBytes, responseBytes.Length, result.RemoteEndPoint);
                }

                _logger.Log(
                    LogCategory.ConnectionInfo,
                    $"UDP: отправлено {responseBytes.Length} байт.",
                    _config.Id,
                    _config.Name);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.Log(
                    LogCategory.ConnectionError,
                    $"UDP: ошибка обмена: {ex.Message}",
                    _config.Id,
                    _config.Name);
            }
        }
    }

    private static async Task AwaitWithoutThrowingAsync(Task task)
    {
        try
        {
            await task;
        }
        catch
        {
        }
    }
}
