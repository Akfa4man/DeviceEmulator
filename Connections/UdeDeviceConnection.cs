using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using DeviceEmulator.Models;
using DeviceEmulator.Services;
using Microsoft.Win32.SafeHandles;

namespace DeviceEmulator.Connections;

public sealed class UdeDeviceConnection : IDeviceConnection
{
    private const string ControllerPath = @"\\.\DeviceEmulatorUde";
    private const int MaxTransferSize = 4096;
    private const int ErrorNoMoreItems = 259;
    private const int PollIntervalMilliseconds = 10;

    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;

    private const uint IoctlPlugIn = 0x0022E000;
    private const uint IoctlPlugOut = 0x0022E004;
    private const uint IoctlReadRequest = 0x0022E008;
    private const uint IoctlWriteResponse = 0x0022E00C;

    private readonly DeviceConfig _config;
    private readonly SessionLogger _logger;
    private readonly object _lifecycleLock = new();
    private SafeFileHandle? _controllerHandle;
    private CancellationTokenSource? _pollCancellation;
    private Task? _pollTask;

    public UdeDeviceConnection(DeviceConfig config, SessionLogger logger)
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
        lock (_lifecycleLock)
        {
            if (_controllerHandle is not null)
            {
                return Task.CompletedTask;
            }

            var handle = CreateFile(
                ControllerPath,
                GenericRead | GenericWrite,
                FileShareRead | FileShareWrite,
                IntPtr.Zero,
                OpenExisting,
                0,
                IntPtr.Zero);

            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new InvalidOperationException(
                    "Контроллер UdeCx не найден. Соберите и установите драйвер Drivers\\Ude\\DeviceEmulatorUde.inf. " +
                    new Win32Exception(error).Message);
            }

            try
            {
                var plugIn = new byte[8];
                BitConverter.GetBytes(1u).CopyTo(plugIn, 0);
                BitConverter.GetBytes(_config.UsbVendorId).CopyTo(plugIn, 4);
                BitConverter.GetBytes(_config.UsbProductId).CopyTo(plugIn, 6);
                InvokeIoctl(handle, IoctlPlugIn, plugIn, null, "подключить виртуальное USB-устройство");

                _controllerHandle = handle;
                _pollCancellation = new CancellationTokenSource();
                _pollTask = Task.Run(() => PollRequestsGuardedAsync(handle, _pollCancellation.Token));
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        _logger.Log(
            LogCategory.ConnectionInfo,
            $"USB/UdeCx: виртуальное устройство {UsbDeviceIdentity.Format(_config.UsbVendorId, _config.UsbProductId)} подключено; " +
            "bulk OUT=0x01, IN=0x81.",
            _config.Id,
            _config.Name);

        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        SafeFileHandle? handle;
        CancellationTokenSource? cancellation;
        Task? pollTask;

        lock (_lifecycleLock)
        {
            handle = _controllerHandle;
            cancellation = _pollCancellation;
            pollTask = _pollTask;
            _controllerHandle = null;
            _pollCancellation = null;
            _pollTask = null;
        }

        if (handle is null)
        {
            return;
        }

        cancellation?.Cancel();
        if (pollTask is not null)
        {
            try
            {
                await pollTask;
            }
            catch (OperationCanceledException)
            {
            }
        }

        try
        {
            if (!handle.IsInvalid && !handle.IsClosed)
            {
                InvokeIoctl(handle, IoctlPlugOut, null, null, "отключить виртуальное USB-устройство");
            }
        }
        finally
        {
            handle.Dispose();
            cancellation?.Dispose();
        }

        _logger.Log(
            LogCategory.ConnectionInfo,
            "USB/UdeCx: виртуальное устройство отключено.",
            _config.Id,
            _config.Name);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }

    private async Task PollRequestsAsync(SafeFileHandle handle, CancellationToken cancellationToken)
    {
        var requestBuffer = new byte[MaxTransferSize];

        while (!cancellationToken.IsCancellationRequested)
        {
            if (!DeviceIoControl(
                    handle,
                    IoctlReadRequest,
                    null,
                    0,
                    requestBuffer,
                    requestBuffer.Length,
                    out var bytesReturned,
                    IntPtr.Zero))
            {
                var error = Marshal.GetLastWin32Error();
                if (error == ErrorNoMoreItems)
                {
                    await Task.Delay(PollIntervalMilliseconds, cancellationToken);
                    continue;
                }

                if (cancellationToken.IsCancellationRequested || handle.IsClosed)
                {
                    return;
                }

                throw new Win32Exception(error, "Ошибка чтения bulk OUT из драйвера UdeCx.");
            }

            var requestText = Encoding.UTF8.GetString(requestBuffer, 0, checked((int)bytesReturned));
            _logger.Log(
                LogCategory.ConnectionInfo,
                $"USB/UdeCx: получено {bytesReturned} байт через bulk OUT: {requestText}",
                _config.Id,
                _config.Name);

            var responseBytes = Encoding.UTF8.GetBytes(ResponseTableMatcher.GetResponse(_config, requestText));
            if (responseBytes.Length > MaxTransferSize)
            {
                throw new InvalidOperationException(
                    $"USB/UdeCx: ответ содержит {responseBytes.Length} байт, максимум {MaxTransferSize}.");
            }

            InvokeIoctl(handle, IoctlWriteResponse, responseBytes, null, "передать bulk IN ответ");
            _logger.Log(
                LogCategory.ConnectionInfo,
                $"USB/UdeCx: подготовлено {responseBytes.Length} байт для bulk IN.",
                _config.Id,
                _config.Name);
        }
    }

    private async Task PollRequestsGuardedAsync(SafeFileHandle handle, CancellationToken cancellationToken)
    {
        try
        {
            await PollRequestsAsync(handle, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.Log(
                LogCategory.ConnectionError,
                $"USB/UdeCx: обмен остановлен из-за ошибки: {ex.Message}",
                _config.Id,
                _config.Name);
        }
    }

    private static void InvokeIoctl(
        SafeFileHandle handle,
        uint code,
        byte[]? input,
        byte[]? output,
        string operation)
    {
        if (!DeviceIoControl(
                handle,
                code,
                input,
                input?.Length ?? 0,
                output,
                output?.Length ?? 0,
                out _,
                IntPtr.Zero))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Не удалось {operation}.");
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle device,
        uint ioControlCode,
        [In] byte[]? inputBuffer,
        int inputBufferSize,
        [Out] byte[]? outputBuffer,
        int outputBufferSize,
        out uint bytesReturned,
        IntPtr overlapped);
}
