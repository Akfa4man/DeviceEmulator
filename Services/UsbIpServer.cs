using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using DeviceEmulator.Models;

namespace DeviceEmulator.Services;

public sealed class UsbIpServer
{
    public const string LocalAttachHost = "127.0.0.1";
    private const int UsbIpPort = 3240;
    private const int MaxTransferSize = 4096;
    private const int MaxUsbIpTransferSize = 1024 * 1024;
    private const ushort Version = 0x0111;
    private const ushort OpRequestImport = 0x8003;
    private const ushort OpReplyImport = 0x0003;
    private const ushort OpRequestDeviceList = 0x8005;
    private const ushort OpReplyDeviceList = 0x0005;
    private const uint UsbIpCommandSubmit = 0x00000001;
    private const uint UsbIpCommandUnlink = 0x00000002;
    private const uint UsbIpReplySubmit = 0x00000003;
    private const uint UsbIpReplyUnlink = 0x00000004;
    private const int UsbIpHeaderLength = 48;
    private const int UsbIpDeviceInfoLength = 312;
    private const int UsbIpDeviceInterfaceLength = 4;
    private const int UsbSpeedFull = 2;
    private const int UsbDirectionOut = 0;
    private const int UsbDirectionIn = 1;
    private const int LinuxEnoEnt = -2;
    private const int LinuxEinVal = -22;
    private const int LinuxEPipe = -32;
    private const int LinuxEConnReset = -104;
    private const byte RequestTypeDirectionIn = 0x80;
    private const byte RequestTypeTypeMask = 0x60;
    private const byte StandardRequestType = 0x00;
    private const byte RequestGetStatus = 0x00;
    private const byte RequestClearFeature = 0x01;
    private const byte RequestSetFeature = 0x03;
    private const byte RequestSetAddress = 0x05;
    private const byte RequestGetDescriptor = 0x06;
    private const byte RequestGetConfiguration = 0x08;
    private const byte RequestSetConfiguration = 0x09;
    private const byte RequestGetInterface = 0x0A;
    private const byte RequestSetInterface = 0x0B;
    private const byte DescriptorTypeDevice = 0x01;
    private const byte DescriptorTypeConfiguration = 0x02;
    private const byte DescriptorTypeString = 0x03;
    private const byte EndpointNumberBulk = 0x01;
    private const byte EndpointAddressIn = 0x81;

    private readonly object _lifecycleLock = new();
    private readonly Dictionary<string, UsbIpExportedDevice> _devices = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<int> _allocatedDeviceNumbers = [];
    private readonly List<Task> _clientTasks = [];
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private SessionLogger? _logger;

    private UsbIpServer()
    {
    }

    public static UsbIpServer Shared { get; } = new();

    public Task<UsbIpExportedDevice> RegisterAsync(DeviceConfig config, SessionLogger logger)
    {
        lock (_lifecycleLock)
        {
            _logger ??= logger;
            EnsureStartedLocked(logger);

            var deviceNumber = AllocateDeviceNumber(config.Id);
            var busId = $"1-{deviceNumber.ToString(CultureInfo.InvariantCulture)}";
            var device = new UsbIpExportedDevice(config, busId, deviceNumber, ReleaseDeviceNumber);
            _devices.Add(busId, device);

            return Task.FromResult(device);
        }
    }

    public async Task UnregisterAsync(UsbIpExportedDevice device)
    {
        lock (_lifecycleLock)
        {
            _devices.Remove(device.BusId);
        }

        await device.CloseAsync();

        lock (_lifecycleLock)
        {
            if (_devices.Count == 0)
            {
                StopLocked();
            }
        }
    }

    private void EnsureStartedLocked(SessionLogger logger)
    {
        if (_listener is not null)
        {
            return;
        }

        try
        {
            _cts = new CancellationTokenSource();
            _listener = new TcpListener(IPAddress.Any, UsbIpPort);
            _listener.Start();
            _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }
        catch (Exception ex)
        {
            _listener?.Stop();
            _listener = null;
            _cts?.Dispose();
            _cts = null;
            throw new InvalidOperationException(
                $"Не удалось запустить USB/IP сервер на порту {UsbIpPort}. Проверьте, что порт не занят другим usbipd. {ex.Message}",
                ex);
        }

        logger.Log(
            LogCategory.ConnectionInfo,
            $"USB/IP: сервер слушает 0.0.0.0:{UsbIpPort}; локальный attach использует {LocalAttachHost}:{UsbIpPort}.");
    }

    private void StopLocked()
    {
        _cts?.Cancel();
        _listener?.Stop();
        _listener = null;

        var cts = _cts;
        var acceptTask = _acceptTask;
        var clientTasks = _clientTasks.ToArray();
        _clientTasks.Clear();
        _cts = null;
        _acceptTask = null;

        _ = Task.Run(async () =>
        {
            if (acceptTask is not null)
            {
                await AwaitWithoutThrowingAsync(acceptTask);
            }

            foreach (var clientTask in clientTasks)
            {
                await AwaitWithoutThrowingAsync(clientTask);
            }

            cts?.Dispose();
        });
    }

    private int AllocateDeviceNumber(Guid id)
    {
        var bytes = id.ToByteArray();
        var preferred = (Math.Abs(BitConverter.ToInt32(bytes, 0)) % 120) + 2;

        for (var offset = 0; offset < 125; offset++)
        {
            var candidate = ((preferred + offset - 1) % 126) + 1;
            if (candidate == 1)
            {
                continue;
            }

            if (_allocatedDeviceNumbers.Add(candidate))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException("USB/IP: не удалось выделить свободный busid для устройства.");
    }

    private void ReleaseDeviceNumber(int deviceNumber)
    {
        lock (_lifecycleLock)
        {
            _allocatedDeviceNumbers.Remove(deviceNumber);
        }
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener!.AcceptTcpClientAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger?.Log(LogCategory.ConnectionError, $"USB/IP: ошибка приёма клиента: {ex.Message}");
                continue;
            }

            var task = HandleClientGuardedAsync(client, cancellationToken);
            lock (_lifecycleLock)
            {
                _clientTasks.Add(task);
            }

            _ = task.ContinueWith(
                completedTask =>
                {
                    lock (_lifecycleLock)
                    {
                        _clientTasks.Remove(completedTask);
                    }
                },
                TaskScheduler.Default);
        }
    }

    private async Task HandleClientGuardedAsync(TcpClient client, CancellationToken cancellationToken)
    {
        try
        {
            await HandleClientAsync(client, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.Log(LogCategory.ConnectionError, $"USB/IP: клиент отключён из-за ошибки: {ex.Message}");
        }
        finally
        {
            client.Dispose();
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        var stream = client.GetStream();
        var header = new byte[8];

        if (!await ReadExactlyOrEndAsync(stream, header, cancellationToken))
        {
            return;
        }

        var version = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(0, 2));
        var operation = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2, 2));

        if (version != Version)
        {
            _logger?.Log(
                LogCategory.ConnectionError,
                $"USB/IP: неподдерживаемая версия протокола 0x{version:X4}.");
        }

        switch (operation)
        {
            case OpRequestDeviceList:
                await SendDeviceListAsync(stream, cancellationToken);
                break;
            case OpRequestImport:
                await HandleImportRequestAsync(client, stream, cancellationToken);
                break;
            default:
                _logger?.Log(LogCategory.ConnectionError, $"USB/IP: неизвестная операция 0x{operation:X4}.");
                break;
        }
    }

    private async Task SendDeviceListAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        UsbIpExportedDevice[] devices;
        lock (_lifecycleLock)
        {
            devices = _devices.Values.OrderBy(static device => device.BusId, StringComparer.OrdinalIgnoreCase).ToArray();
        }

        var response = new byte[8 + 4 + devices.Length * (UsbIpDeviceInfoLength + UsbIpDeviceInterfaceLength)];
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(0, 2), Version);
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(2, 2), OpReplyDeviceList);
        BinaryPrimitives.WriteUInt32BigEndian(response.AsSpan(4, 4), 0);
        BinaryPrimitives.WriteUInt32BigEndian(response.AsSpan(8, 4), checked((uint)devices.Length));

        var offset = 12;
        foreach (var device in devices)
        {
            WriteDeviceInfo(response.AsSpan(offset, UsbIpDeviceInfoLength), device);
            offset += UsbIpDeviceInfoLength;
            response[offset++] = 0xFF;
            response[offset++] = 0x00;
            response[offset++] = 0x00;
            response[offset++] = 0x00;
        }

        await stream.WriteAsync(response, cancellationToken);
    }

    private async Task HandleImportRequestAsync(
        TcpClient client,
        NetworkStream stream,
        CancellationToken cancellationToken)
    {
        var busIdBytes = new byte[32];
        if (!await ReadExactlyOrEndAsync(stream, busIdBytes, cancellationToken))
        {
            return;
        }

        var busId = ReadNullTerminatedAscii(busIdBytes);
        UsbIpExportedDevice? device;
        lock (_lifecycleLock)
        {
            _devices.TryGetValue(busId, out device);
        }

        if (device is null)
        {
            await SendImportReplyAsync(stream, null, LinuxEnoEnt, cancellationToken);
            return;
        }

        var session = device.TryOpenSession();
        if (session is null)
        {
            await SendImportReplyAsync(stream, null, LinuxEinVal, cancellationToken);
            return;
        }

        await SendImportReplyAsync(stream, device, 0, cancellationToken);

        try
        {
            await HandleImportedDeviceAsync(client, stream, device, session, cancellationToken);
        }
        finally
        {
            device.CloseSession(session);
        }
    }

    private static async Task SendImportReplyAsync(
        NetworkStream stream,
        UsbIpExportedDevice? device,
        int status,
        CancellationToken cancellationToken)
    {
        var response = new byte[status == 0 && device is not null ? 8 + UsbIpDeviceInfoLength : 8];
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(0, 2), Version);
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(2, 2), OpReplyImport);
        BinaryPrimitives.WriteUInt32BigEndian(response.AsSpan(4, 4), unchecked((uint)status));

        if (status == 0 && device is not null)
        {
            WriteDeviceInfo(response.AsSpan(8, UsbIpDeviceInfoLength), device);
        }

        await stream.WriteAsync(response, cancellationToken);
    }

    private async Task HandleImportedDeviceAsync(
        TcpClient client,
        NetworkStream stream,
        UsbIpExportedDevice device,
        UsbIpDeviceSession session,
        CancellationToken cancellationToken)
    {
        var pendingSubmits = new ConcurrentDictionary<uint, PendingSubmit>();
        using var sessionToken = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.CancellationToken);
        var writeLock = new SemaphoreSlim(1, 1);

        while (!sessionToken.IsCancellationRequested && client.Connected)
        {
            var header = new byte[UsbIpHeaderLength];
            if (!await ReadExactlyOrEndAsync(stream, header, sessionToken.Token))
            {
                break;
            }

            var command = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0, 4));
            var seqnum = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4, 4));

            if (command == UsbIpCommandSubmit)
            {
                var submit = UsbIpSubmitRequest.Parse(header);
                if (submit.TransferBufferLength < 0)
                {
                    throw new InvalidOperationException(
                        $"USB/IP: некорректная длина transfer_buffer_length: {submit.TransferBufferLength}.");
                }

                byte[] payload = [];
                if (submit.Direction == UsbDirectionOut && submit.TransferBufferLength > 0)
                {
                    if (submit.TransferBufferLength > MaxUsbIpTransferSize)
                    {
                        throw new InvalidOperationException(
                            $"USB/IP: OUT transfer слишком большой: {submit.TransferBufferLength} байт.");
                    }

                    payload = new byte[submit.TransferBufferLength];
                    if (!await ReadExactlyOrEndAsync(stream, payload, sessionToken.Token))
                    {
                        break;
                    }
                }

                var pending = new PendingSubmit(seqnum, sessionToken.Token);
                pendingSubmits[seqnum] = pending;
                _ = Task.Run(
                    () => ProcessSubmitGuardedAsync(
                        stream,
                        writeLock,
                        pendingSubmits,
                        pending,
                        submit,
                        payload,
                        device,
                        session),
                    CancellationToken.None);

                continue;
            }

            if (command == UsbIpCommandUnlink)
            {
                var unlinkSeqnum = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(20, 4));
                var status = 0;
                if (pendingSubmits.TryGetValue(unlinkSeqnum, out var pending))
                {
                    pending.MarkUnlinked();
                    status = LinuxEConnReset;
                }

                await SendUnlinkReplyAsync(stream, writeLock, seqnum, status, sessionToken.Token);
                continue;
            }

            throw new InvalidOperationException($"USB/IP: неизвестная команда 0x{command:X8}.");
        }

        foreach (var pending in pendingSubmits.Values)
        {
            pending.Cancel();
        }
    }

    private async Task ProcessSubmitGuardedAsync(
        NetworkStream stream,
        SemaphoreSlim writeLock,
        ConcurrentDictionary<uint, PendingSubmit> pendingSubmits,
        PendingSubmit pending,
        UsbIpSubmitRequest submit,
        byte[] payload,
        UsbIpExportedDevice device,
        UsbIpDeviceSession session)
    {
        try
        {
            var result = await ProcessSubmitAsync(submit, payload, device, session, pending.CancellationToken);
            if (!pending.IsUnlinked && !pending.CancellationToken.IsCancellationRequested)
            {
                await SendSubmitReplyAsync(stream, writeLock, submit.Seqnum, result, pending.CancellationToken);
            }
        }
        catch (OperationCanceledException) when (pending.CancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger?.Log(
                LogCategory.ConnectionError,
                $"USB/IP: ошибка обработки URB seq={submit.Seqnum}: {ex.Message}",
                device.ConfigId,
                device.Name);

            if (!pending.IsUnlinked && !pending.CancellationToken.IsCancellationRequested)
            {
                var result = new UsbIpTransferResult(LinuxEinVal, [], 0);
                await SendSubmitReplyAsync(stream, writeLock, submit.Seqnum, result, CancellationToken.None);
            }
        }
        finally
        {
            pendingSubmits.TryRemove(pending.Seqnum, out _);
            pending.Dispose();
        }
    }

    private async Task<UsbIpTransferResult> ProcessSubmitAsync(
        UsbIpSubmitRequest submit,
        byte[] payload,
        UsbIpExportedDevice device,
        UsbIpDeviceSession session,
        CancellationToken cancellationToken)
    {
        if (submit.Endpoint == 0)
        {
            return HandleControlTransfer(submit, payload, device);
        }

        if (IsBulkOutEndpoint(submit))
        {
            if (payload.Length > MaxTransferSize)
            {
                return new UsbIpTransferResult(LinuxEinVal, [], 0);
            }

            var requestText = Encoding.UTF8.GetString(payload);
            var response = device.HandleBulkOut(requestText);
            await session.QueueResponseAsync(response, cancellationToken);

            _logger?.Log(
                LogCategory.ConnectionInfo,
                $"USB/IP: получено {payload.Length} байт через bulk OUT: {requestText}",
                device.ConfigId,
                device.Name);

            return new UsbIpTransferResult(0, [], payload.Length);
        }

        if (IsBulkInEndpoint(submit))
        {
            var data = await session.ReadResponseAsync(submit.TransferBufferLength, cancellationToken);

            _logger?.Log(
                LogCategory.ConnectionInfo,
                $"USB/IP: отправлено {data.Length} байт через bulk IN.",
                device.ConfigId,
                device.Name);

            return new UsbIpTransferResult(0, data, data.Length);
        }

        return new UsbIpTransferResult(LinuxEPipe, [], 0);
    }

    private static bool IsBulkOutEndpoint(UsbIpSubmitRequest submit)
    {
        return submit.Direction == UsbDirectionOut
            && submit.Endpoint == EndpointNumberBulk;
    }

    private static bool IsBulkInEndpoint(UsbIpSubmitRequest submit)
    {
        return submit.Direction == UsbDirectionIn
            && (submit.Endpoint == EndpointNumberBulk || submit.Endpoint == EndpointAddressIn);
    }

    private static UsbIpTransferResult HandleControlTransfer(
        UsbIpSubmitRequest submit,
        byte[] payload,
        UsbIpExportedDevice device)
    {
        var setup = submit.Setup;
        var isIn = (setup.RequestType & RequestTypeDirectionIn) != 0;
        var requestType = (byte)(setup.RequestType & RequestTypeTypeMask);

        if (requestType != StandardRequestType)
        {
            return new UsbIpTransferResult(LinuxEPipe, [], 0);
        }

        return setup.Request switch
        {
            RequestGetStatus when isIn => new UsbIpTransferResult(0, [0x00, 0x00], 2),
            RequestClearFeature or RequestSetFeature when !isIn => new UsbIpTransferResult(0, [], payload.Length),
            RequestSetAddress when !isIn => new UsbIpTransferResult(0, [], payload.Length),
            RequestGetDescriptor when isIn => GetDescriptor(setup, device),
            RequestGetConfiguration when isIn => new UsbIpTransferResult(0, [device.ConfigurationValue], 1),
            RequestSetConfiguration when !isIn => SetConfiguration(device, setup, payload.Length),
            RequestGetInterface when isIn => new UsbIpTransferResult(0, [0x00], 1),
            RequestSetInterface when !isIn => new UsbIpTransferResult(0, [], payload.Length),
            _ => new UsbIpTransferResult(LinuxEPipe, [], 0)
        };
    }

    private static UsbIpTransferResult SetConfiguration(UsbIpExportedDevice device, UsbSetupPacket setup, int actualLength)
    {
        device.SetConfiguration((byte)(setup.Value & 0xFF));
        return new UsbIpTransferResult(0, [], actualLength);
    }

    private static UsbIpTransferResult GetDescriptor(UsbSetupPacket setup, UsbIpExportedDevice device)
    {
        var descriptorType = (byte)(setup.Value >> 8);
        var descriptorIndex = (byte)(setup.Value & 0xFF);
        var descriptor = descriptorType switch
        {
            DescriptorTypeDevice => device.DeviceDescriptor,
            DescriptorTypeConfiguration => UsbIpExportedDevice.ConfigurationDescriptor,
            DescriptorTypeString => device.GetStringDescriptor(descriptorIndex),
            _ => null
        };

        if (descriptor is null)
        {
            return new UsbIpTransferResult(LinuxEPipe, [], 0);
        }

        var length = Math.Min(setup.Length, descriptor.Length);
        var data = descriptor.AsSpan(0, length).ToArray();
        return new UsbIpTransferResult(0, data, data.Length);
    }

    private static async Task SendSubmitReplyAsync(
        NetworkStream stream,
        SemaphoreSlim writeLock,
        uint seqnum,
        UsbIpTransferResult result,
        CancellationToken cancellationToken)
    {
        var response = new byte[UsbIpHeaderLength + result.Payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(response.AsSpan(0, 4), UsbIpReplySubmit);
        BinaryPrimitives.WriteUInt32BigEndian(response.AsSpan(4, 4), seqnum);
        BinaryPrimitives.WriteUInt32BigEndian(response.AsSpan(8, 4), 0);
        BinaryPrimitives.WriteUInt32BigEndian(response.AsSpan(12, 4), 0);
        BinaryPrimitives.WriteUInt32BigEndian(response.AsSpan(16, 4), 0);
        BinaryPrimitives.WriteInt32BigEndian(response.AsSpan(20, 4), result.Status);
        BinaryPrimitives.WriteInt32BigEndian(response.AsSpan(24, 4), result.ActualLength);
        BinaryPrimitives.WriteUInt32BigEndian(response.AsSpan(28, 4), 0);
        BinaryPrimitives.WriteUInt32BigEndian(response.AsSpan(32, 4), 0xFFFFFFFF);
        BinaryPrimitives.WriteUInt32BigEndian(response.AsSpan(36, 4), 0);
        if (result.Payload.Length > 0)
        {
            result.Payload.CopyTo(response.AsSpan(UsbIpHeaderLength));
        }

        await WriteLockedAsync(stream, writeLock, response, cancellationToken);
    }

    private static async Task SendUnlinkReplyAsync(
        NetworkStream stream,
        SemaphoreSlim writeLock,
        uint seqnum,
        int status,
        CancellationToken cancellationToken)
    {
        var response = new byte[UsbIpHeaderLength];
        BinaryPrimitives.WriteUInt32BigEndian(response.AsSpan(0, 4), UsbIpReplyUnlink);
        BinaryPrimitives.WriteUInt32BigEndian(response.AsSpan(4, 4), seqnum);
        BinaryPrimitives.WriteUInt32BigEndian(response.AsSpan(8, 4), 0);
        BinaryPrimitives.WriteUInt32BigEndian(response.AsSpan(12, 4), 0);
        BinaryPrimitives.WriteUInt32BigEndian(response.AsSpan(16, 4), 0);
        BinaryPrimitives.WriteInt32BigEndian(response.AsSpan(20, 4), status);
        BinaryPrimitives.WriteUInt32BigEndian(response.AsSpan(32, 4), 0xFFFFFFFF);

        await WriteLockedAsync(stream, writeLock, response, cancellationToken);
    }

    private static async Task WriteLockedAsync(
        NetworkStream stream,
        SemaphoreSlim writeLock,
        byte[] response,
        CancellationToken cancellationToken)
    {
        await writeLock.WaitAsync(cancellationToken);
        try
        {
            await stream.WriteAsync(response, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }
        finally
        {
            writeLock.Release();
        }
    }

    private static void WriteDeviceInfo(Span<byte> destination, UsbIpExportedDevice device)
    {
        destination.Clear();
        WriteNullTerminatedAscii(destination[..256], device.Path);
        WriteNullTerminatedAscii(destination.Slice(256, 32), device.BusId);
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(288, 4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(292, 4), checked((uint)device.DeviceNumber));
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(296, 4), UsbSpeedFull);
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(300, 2), device.VendorId);
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(302, 2), device.ProductId);
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(304, 2), 0x0100);
        destination[306] = 0x00;
        destination[307] = 0x00;
        destination[308] = 0x00;
        destination[309] = 0x01;
        destination[310] = 0x01;
        destination[311] = 0x01;
    }

    private static void WriteNullTerminatedAscii(Span<byte> destination, string value)
    {
        var bytes = Encoding.ASCII.GetBytes(value);
        bytes.AsSpan(0, Math.Min(bytes.Length, destination.Length - 1)).CopyTo(destination);
    }

    private static string ReadNullTerminatedAscii(ReadOnlySpan<byte> source)
    {
        var length = source.IndexOf((byte)0);
        if (length < 0)
        {
            length = source.Length;
        }

        return Encoding.ASCII.GetString(source[..length]);
    }

    private static async Task<bool> ReadExactlyOrEndAsync(
        NetworkStream stream,
        byte[] buffer,
        CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), cancellationToken);
            if (read == 0)
            {
                return false;
            }

            offset += read;
        }

        return true;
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

    private sealed class PendingSubmit : IDisposable
    {
        private readonly CancellationTokenSource _cts;

        public PendingSubmit(uint seqnum, CancellationToken parentToken)
        {
            Seqnum = seqnum;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
        }

        public uint Seqnum { get; }

        public CancellationToken CancellationToken => _cts.Token;

        public bool IsUnlinked { get; private set; }

        public void MarkUnlinked()
        {
            IsUnlinked = true;
            Cancel();
        }

        public void Cancel()
        {
            _cts.Cancel();
        }

        public void Dispose()
        {
            _cts.Dispose();
        }
    }

    private readonly record struct UsbIpTransferResult(int Status, byte[] Payload, int ActualLength);

    private readonly record struct UsbIpSubmitRequest(
        uint Seqnum,
        int Direction,
        int Endpoint,
        int TransferBufferLength,
        UsbSetupPacket Setup)
    {
        public static UsbIpSubmitRequest Parse(ReadOnlySpan<byte> header)
        {
            return new UsbIpSubmitRequest(
                BinaryPrimitives.ReadUInt32BigEndian(header.Slice(4, 4)),
                BinaryPrimitives.ReadInt32BigEndian(header.Slice(12, 4)),
                BinaryPrimitives.ReadInt32BigEndian(header.Slice(16, 4)),
                BinaryPrimitives.ReadInt32BigEndian(header.Slice(24, 4)),
                UsbSetupPacket.Parse(header.Slice(40, 8)));
        }
    }

    private readonly record struct UsbSetupPacket(byte RequestType, byte Request, ushort Value, ushort Index, ushort Length)
    {
        public static UsbSetupPacket Parse(ReadOnlySpan<byte> setup)
        {
            return new UsbSetupPacket(
                setup[0],
                setup[1],
                BinaryPrimitives.ReadUInt16LittleEndian(setup.Slice(2, 2)),
                BinaryPrimitives.ReadUInt16LittleEndian(setup.Slice(4, 2)),
                BinaryPrimitives.ReadUInt16LittleEndian(setup.Slice(6, 2)));
        }
    }
}

public sealed class UsbIpExportedDevice
{
    private const int MaxTransferSize = 4096;
    private readonly object _stateLock = new();
    private readonly Action<int> _releaseDeviceNumber;
    private DeviceConfig _config;
    private UsbIpDeviceSession? _session;
    private bool _closed;

    public UsbIpExportedDevice(DeviceConfig config, string busId, int deviceNumber, Action<int> releaseDeviceNumber)
    {
        _config = config.Clone();
        BusId = busId;
        DeviceNumber = deviceNumber;
        _releaseDeviceNumber = releaseDeviceNumber;
        Path = $"/sys/devices/virtual/device-emulator/usb1/{busId}";
        DeviceDescriptor = CreateDeviceDescriptor(_config.UsbVendorId, _config.UsbProductId);
        StringDescriptors =
        [
            CreateStringDescriptor("DeviceEmulator"),
            CreateStringDescriptor("USB/IP bulk device"),
            CreateStringDescriptor(_config.Id.ToString("N")[..12])
        ];
    }

    public static byte[] ConfigurationDescriptor { get; } =
    [
        0x09, 0x02, 0x20, 0x00, 0x01, 0x01, 0x00, 0x80, 0x32,
        0x09, 0x04, 0x00, 0x00, 0x02, 0xFF, 0x00, 0x00, 0x00,
        0x07, 0x05, 0x01, 0x02, 0x40, 0x00, 0x00,
        0x07, 0x05, 0x81, 0x02, 0x40, 0x00, 0x00
    ];

    public Guid ConfigId => _config.Id;

    public string Name => _config.Name;

    public string BusId { get; }

    public int DeviceNumber { get; }

    public string Path { get; }

    public ushort VendorId => _config.UsbVendorId;

    public ushort ProductId => _config.UsbProductId;

    public byte ConfigurationValue { get; private set; } = 1;

    public byte[] DeviceDescriptor { get; }

    private IReadOnlyList<byte[]> StringDescriptors { get; }

    public UsbIpDeviceSession? TryOpenSession()
    {
        lock (_stateLock)
        {
            if (_closed || _session is not null)
            {
                return null;
            }

            _session = new UsbIpDeviceSession();
            ConfigurationValue = 1;
            return _session;
        }
    }

    public void CloseSession(UsbIpDeviceSession session)
    {
        lock (_stateLock)
        {
            if (!ReferenceEquals(_session, session))
            {
                return;
            }

            _session = null;
        }

        session.Dispose();
    }

    public async Task CloseAsync()
    {
        UsbIpDeviceSession? session;
        lock (_stateLock)
        {
            if (_closed)
            {
                return;
            }

            _closed = true;
            session = _session;
            _session = null;
        }

        session?.Dispose();
        _releaseDeviceNumber(DeviceNumber);
        await Task.CompletedTask;
    }

    public void UpdateResponseTable(IEnumerable<ResponseTableEntry> responseTable)
    {
        lock (_stateLock)
        {
            _config.UpdateResponseTable(responseTable);
        }
    }

    public void SetConfiguration(byte configurationValue)
    {
        lock (_stateLock)
        {
            ConfigurationValue = configurationValue;
        }
    }

    public byte[] HandleBulkOut(string requestText)
    {
        string responseText;
        lock (_stateLock)
        {
            responseText = ResponseTableMatcher.GetResponse(_config, requestText);
        }

        var responseBytes = Encoding.UTF8.GetBytes(responseText);
        if (responseBytes.Length > MaxTransferSize)
        {
            throw new InvalidOperationException(
                $"USB/IP: ответ содержит {responseBytes.Length} байт, максимум {MaxTransferSize}.");
        }

        return responseBytes;
    }

    public byte[]? GetStringDescriptor(byte index)
    {
        if (index == 0)
        {
            return [0x04, 0x03, 0x09, 0x04];
        }

        var descriptorIndex = index - 1;
        return descriptorIndex >= 0 && descriptorIndex < StringDescriptors.Count
            ? StringDescriptors[descriptorIndex]
            : null;
    }

    private static byte[] CreateDeviceDescriptor(ushort vendorId, ushort productId)
    {
        return
        [
            0x12,
            0x01,
            0x00,
            0x02,
            0x00,
            0x00,
            0x00,
            0x40,
            (byte)(vendorId & 0xFF),
            (byte)(vendorId >> 8),
            (byte)(productId & 0xFF),
            (byte)(productId >> 8),
            0x00,
            0x01,
            0x01,
            0x02,
            0x03,
            0x01
        ];
    }

    private static byte[] CreateStringDescriptor(string value)
    {
        var utf16 = Encoding.Unicode.GetBytes(value);
        var length = Math.Min(utf16.Length + 2, byte.MaxValue);
        var descriptor = new byte[length];
        descriptor[0] = (byte)length;
        descriptor[1] = 0x03;
        utf16.AsSpan(0, length - 2).CopyTo(descriptor.AsSpan(2));
        return descriptor;
    }
}

public sealed class UsbIpDeviceSession : IDisposable
{
    private readonly Channel<byte[]> _responses = Channel.CreateUnbounded<byte[]>(
        new UnboundedChannelOptions
        {
            SingleReader = false,
            SingleWriter = false
        });
    private readonly SemaphoreSlim _responseLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private byte[]? _currentResponse;
    private int _currentResponseOffset;

    public CancellationToken CancellationToken => _cts.Token;

    public async Task QueueResponseAsync(byte[] response, CancellationToken cancellationToken)
    {
        await _responses.Writer.WriteAsync(response, cancellationToken);
    }

    public async Task<byte[]> ReadResponseAsync(int maxLength, CancellationToken cancellationToken)
    {
        if (maxLength <= 0)
        {
            return [];
        }

        using var linkedToken = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
        await _responseLock.WaitAsync(linkedToken.Token);
        try
        {
            if (_currentResponse is null || _currentResponseOffset >= _currentResponse.Length)
            {
                _currentResponse = await _responses.Reader.ReadAsync(linkedToken.Token);
                _currentResponseOffset = 0;
            }

            var available = _currentResponse.Length - _currentResponseOffset;
            var length = Math.Min(available, maxLength);
            var result = _currentResponse.AsSpan(_currentResponseOffset, length).ToArray();
            _currentResponseOffset += length;

            if (_currentResponseOffset >= _currentResponse.Length)
            {
                _currentResponse = null;
                _currentResponseOffset = 0;
            }

            return result;
        }
        finally
        {
            _responseLock.Release();
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _responses.Writer.TryComplete();
        _cts.Dispose();
        _responseLock.Dispose();
    }
}
