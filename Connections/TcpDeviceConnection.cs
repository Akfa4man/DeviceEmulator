using System.Net;
using System.Net.Sockets;
using System.Text;
using DeviceEmulator.Models;
using DeviceEmulator.Services;

namespace DeviceEmulator.Connections;

public sealed class TcpDeviceConnection : IDeviceConnection
{
    private readonly DeviceConfig _config;
    private readonly SessionLogger _logger;
    private readonly List<Task> _clientTasks = [];
    private readonly object _clientTasksLock = new();
    private CancellationTokenSource? _cts;
    private TcpListener? _listener;
    private Task? _acceptLoopTask;

    public TcpDeviceConnection(DeviceConfig config, SessionLogger logger)
    {
        _config = config;
        _logger = logger;
    }

    public Task StartAsync()
    {
        var endpoint = EndpointParser.ParseLocalNetworkEndpoint(_config.RequestEndpoint);
        _cts = new CancellationTokenSource();
        _listener = new TcpListener(endpoint.Address, endpoint.Port);
        _listener.Start();
        _acceptLoopTask = Task.Run(() => AcceptLoopAsync(_cts.Token));

        _logger.Log(
            LogCategory.ConnectionInfo,
            $"TCP: прослушивание {endpoint} запущено.",
            _config.Id,
            _config.Name);

        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        if (_cts is null && _listener is null && _acceptLoopTask is null)
        {
            return;
        }

        _cts?.Cancel();
        _listener?.Stop();

        if (_acceptLoopTask is not null)
        {
            await AwaitWithoutThrowingAsync(_acceptLoopTask);
        }

        Task[] clientTasks;
        lock (_clientTasksLock)
        {
            clientTasks = _clientTasks.ToArray();
            _clientTasks.Clear();
        }

        if (clientTasks.Length > 0)
        {
            await AwaitWithoutThrowingAsync(Task.WhenAll(clientTasks));
        }

        _cts?.Dispose();
        _cts = null;
        _listener = null;
        _acceptLoopTask = null;

        _logger.Log(
            LogCategory.ConnectionInfo,
            "TCP: соединение остановлено.",
            _config.Id,
            _config.Name);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        if (_listener is null)
        {
            return;
        }

        while (!token.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(token);
                var task = HandleClientAsync(client, token);

                lock (_clientTasksLock)
                {
                    _clientTasks.Add(task);
                }

                _ = task.ContinueWith(
                    completedTask =>
                    {
                        lock (_clientTasksLock)
                        {
                            _clientTasks.Remove(completedTask);
                        }
                    },
                    TaskScheduler.Default);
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
                    $"TCP: ошибка приема клиента: {ex.Message}",
                    _config.Id,
                    _config.Name);
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken token)
    {
        var remoteEndpoint = client.Client.RemoteEndPoint?.ToString() ?? "unknown";

        try
        {
            using (client)
            {
                var stream = client.GetStream();
                var buffer = new byte[8192];

                while (!token.IsCancellationRequested)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), token);
                    if (read == 0)
                    {
                        break;
                    }

                    var requestText = Encoding.UTF8.GetString(buffer, 0, read);
                    _logger.Log(
                        LogCategory.ConnectionInfo,
                        $"TCP: от {remoteEndpoint} получено {read} байт: {requestText}",
                        _config.Id,
                        _config.Name);

                    if (!ResponseTableMatcher.TryGetResponse(_config, requestText, out var responseText))
                    {
                        _logger.Log(
                            LogCategory.ConnectionInfo,
                            "TCP: ответ для запроса не найден, отправка пропущена.",
                            _config.Id,
                            _config.Name);
                        continue;
                    }

                    var responseBytes = Encoding.UTF8.GetBytes(responseText);

                    if (_config.UseSeparateResponseEndpoint)
                    {
                        await SendToSeparateEndpointAsync(responseBytes, token);
                    }
                    else
                    {
                        await stream.WriteAsync(responseBytes, token);
                        await stream.FlushAsync(token);
                    }

                    _logger.Log(
                        LogCategory.ConnectionInfo,
                        $"TCP: отправлено {responseBytes.Length} байт.",
                        _config.Id,
                        _config.Name);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                _logger.Log(
                    LogCategory.ConnectionError,
                    $"TCP: ошибка обмена с {remoteEndpoint}: {ex.Message}",
                    _config.Id,
                    _config.Name);
            }
        }
    }

    private async Task SendToSeparateEndpointAsync(byte[] responseBytes, CancellationToken token)
    {
        var endpoint = EndpointParser.ParseNetworkEndpoint(_config.ResponseEndpoint);
        using var responseClient = new TcpClient();

        await responseClient.ConnectAsync(endpoint.Address, endpoint.Port, token);
        await using var responseStream = responseClient.GetStream();

        await responseStream.WriteAsync(responseBytes, token);
        await responseStream.FlushAsync(token);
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
