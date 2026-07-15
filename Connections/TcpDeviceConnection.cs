using System.IO;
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
    private readonly List<TcpClient> _responseClients = [];
    private readonly object _responseClientsLock = new();
    private readonly SemaphoreSlim _responseWriteLock = new(1, 1);
    private CancellationTokenSource? _cts;
    private TcpListener? _listener;
    private TcpListener? _responseListener;
    private Task? _acceptLoopTask;
    private Task? _responseAcceptLoopTask;

    public TcpDeviceConnection(DeviceConfig config, SessionLogger logger)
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

        _cts = new CancellationTokenSource();

        try
        {
            _listener = CreateListener(endpoint);
            _listener.Start();

            if (responseEndpoint is not null)
            {
                _responseListener = CreateListener(responseEndpoint);
                _responseListener.Start();
            }

            _acceptLoopTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
            if (_responseListener is not null)
            {
                _responseAcceptLoopTask = Task.Run(() => ResponseAcceptLoopAsync(_cts.Token));
            }
        }
        catch
        {
            _listener?.Stop();
            _responseListener?.Stop();
            _cts.Dispose();
            _listener = null;
            _responseListener = null;
            _cts = null;
            throw;
        }

        var message = responseEndpoint is null
            ? $"TCP: прослушивание {endpoint} запущено."
            : $"TCP: прослушивание входа {endpoint} и порта ответа {responseEndpoint} запущено.";

        _logger.Log(
            LogCategory.ConnectionInfo,
            message,
            _config.Id,
            _config.Name);

        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        if (_cts is null
            && _listener is null
            && _responseListener is null
            && _acceptLoopTask is null
            && _responseAcceptLoopTask is null)
        {
            return;
        }

        _cts?.Cancel();
        _listener?.Stop();
        _responseListener?.Stop();
        CloseResponseClients();

        if (_acceptLoopTask is not null)
        {
            await AwaitWithoutThrowingAsync(_acceptLoopTask);
        }

        if (_responseAcceptLoopTask is not null)
        {
            await AwaitWithoutThrowingAsync(_responseAcceptLoopTask);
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
        _responseListener = null;
        _acceptLoopTask = null;
        _responseAcceptLoopTask = null;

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

    private static TcpListener CreateListener(IPEndPoint endpoint)
    {
        var listener = new TcpListener(endpoint);
        listener.Server.ExclusiveAddressUse = true;
        return listener;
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

    private async Task ResponseAcceptLoopAsync(CancellationToken token)
    {
        if (_responseListener is null)
        {
            return;
        }

        while (!token.IsCancellationRequested)
        {
            try
            {
                var client = await _responseListener.AcceptTcpClientAsync(token);
                var remoteEndpoint = client.Client.RemoteEndPoint?.ToString() ?? "unknown";

                lock (_responseClientsLock)
                {
                    _responseClients.Add(client);
                }

                _logger.Log(
                    LogCategory.ConnectionInfo,
                    $"TCP: клиент {remoteEndpoint} подключен к порту ответа.",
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
                    $"TCP: ошибка приема клиента порта ответа: {ex.Message}",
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

                    var responseBytes = Encoding.UTF8.GetBytes(ResponseTableMatcher.GetResponse(_config, requestText));
                    var sent = false;

                    if (_config.UseSeparateResponseEndpoint)
                    {
                        sent = await SendToSeparateEndpointAsync(responseBytes, token);
                    }
                    else
                    {
                        await stream.WriteAsync(responseBytes, token);
                        await stream.FlushAsync(token);
                        sent = true;
                    }

                    if (sent)
                    {
                        _logger.Log(
                            LogCategory.ConnectionInfo,
                            $"TCP: отправлено {responseBytes.Length} байт.",
                            _config.Id,
                            _config.Name);
                    }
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

    private async Task<bool> SendToSeparateEndpointAsync(byte[] responseBytes, CancellationToken token)
    {
        await _responseWriteLock.WaitAsync(token);

        try
        {
            TcpClient[] clients;
            lock (_responseClientsLock)
            {
                clients = _responseClients.ToArray();
            }

            if (clients.Length == 0)
            {
                _logger.Log(
                    LogCategory.ConnectionError,
                    "TCP: нет подключенных клиентов на порту ответа, ответ не отправлен.",
                    _config.Id,
                    _config.Name);
                return false;
            }

            var sent = false;
            var disconnectedClients = new List<TcpClient>();

            foreach (var client in clients)
            {
                try
                {
                    var stream = client.GetStream();
                    await stream.WriteAsync(responseBytes, token);
                    await stream.FlushAsync(token);
                    sent = true;
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
                {
                    disconnectedClients.Add(client);
                }
            }

            RemoveResponseClients(disconnectedClients);

            if (!sent)
            {
                _logger.Log(
                    LogCategory.ConnectionError,
                    "TCP: все клиенты порта ответа отключены, ответ не отправлен.",
                    _config.Id,
                    _config.Name);
            }

            return sent;
        }
        finally
        {
            _responseWriteLock.Release();
        }
    }

    private void RemoveResponseClients(IReadOnlyCollection<TcpClient> clients)
    {
        if (clients.Count == 0)
        {
            return;
        }

        lock (_responseClientsLock)
        {
            foreach (var client in clients)
            {
                _responseClients.Remove(client);
            }
        }

        foreach (var client in clients)
        {
            CloseClient(client);
        }
    }

    private void CloseResponseClients()
    {
        TcpClient[] clients;
        lock (_responseClientsLock)
        {
            clients = _responseClients.ToArray();
            _responseClients.Clear();
        }

        foreach (var client in clients)
        {
            CloseClient(client);
        }
    }

    private static void CloseClient(TcpClient client)
    {
        try
        {
            client.Close();
        }
        catch
        {
        }

        client.Dispose();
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
