using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using DeviceEmulator.Models;

namespace DeviceEmulator.Services;

public static class UsbIpClient
{
    private const int CommandTimeoutMilliseconds = 20000;
    private static readonly Regex PortRegex = new(@"\bport\s+(\d+)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static async Task<int?> AttachAsync(string busId, SessionLogger logger, DeviceConfig config)
    {
        var executable = FindUsbIpExecutable()
            ?? throw new InvalidOperationException(
                "usbip.exe не найден. Установите USBip 3.x для Windows и добавьте usbip.exe в PATH " +
                "или задайте переменную окружения USBIP_EXE.");

        var result = await RunUsbIpAsync(
            executable,
            ["attach", "-r", UsbIpServer.LocalAttachHost, "-b", busId],
            CancellationToken.None);

        LogCommand(logger, config, "USB/IP attach", result);

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"USBip 3.x Emulated Host Controller не подключил устройство {busId}. {FormatCommandOutput(result)}");
        }

        return TryParsePort(result.StandardOutput) ?? TryParsePort(result.StandardError);
    }

    public static async Task DetachAsync(int port, SessionLogger logger, DeviceConfig config)
    {
        var executable = FindUsbIpExecutable();
        if (executable is null)
        {
            logger.Log(
                LogCategory.ConnectionError,
                "USB/IP detach пропущен: usbip.exe не найден.",
                config.Id,
                config.Name);
            return;
        }

        var result = await RunUsbIpAsync(
            executable,
            ["detach", "-p", port.ToString(System.Globalization.CultureInfo.InvariantCulture)],
            CancellationToken.None);

        LogCommand(logger, config, $"USB/IP detach port {port}", result);
    }

    private static string? FindUsbIpExecutable()
    {
        var explicitPath = Environment.GetEnvironmentVariable("USBIP_EXE");
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
        {
            return explicitPath;
        }

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var candidate = Path.Combine(directory, "usbip.exe");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var candidates = new[]
        {
            Path.Combine(programFiles, "USBip", "usbip.exe"),
            Path.Combine(programFiles, "usbip", "usbip.exe"),
            Path.Combine(programFiles, "USBip-Win", "usbip.exe"),
            Path.Combine(programFiles, "usbip-win2", "usbip.exe"),
            Path.Combine(programFilesX86, "USBip", "usbip.exe"),
            Path.Combine(programFilesX86, "usbip", "usbip.exe"),
            Path.Combine(programFilesX86, "USBip-Win", "usbip.exe"),
            Path.Combine(programFilesX86, "usbip-win2", "usbip.exe")
        };

        return candidates.FirstOrDefault(File.Exists);
    }

    private static async Task<UsbIpCommandResult> RunUsbIpAsync(
        string executable,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CommandTimeoutMilliseconds);

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = executable,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            }
        };

        foreach (var argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        process.Start();

        var standardOutputTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var standardErrorTask = process.StandardError.ReadToEndAsync(timeout.Token);

        try
        {
            await process.WaitForExitAsync(timeout.Token);
            var standardOutput = await standardOutputTask;
            var standardError = await standardErrorTask;

            return new UsbIpCommandResult(process.ExitCode, standardOutput, standardError);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            TryKill(process);
            throw new TimeoutException($"Команда usbip.exe не завершилась за {CommandTimeoutMilliseconds / 1000} секунд.");
        }
    }

    private static int? TryParsePort(string text)
    {
        var match = PortRegex.Match(text);
        if (!match.Success)
        {
            return null;
        }

        return int.TryParse(match.Groups[1].Value, out var port)
            ? port
            : null;
    }

    private static void LogCommand(SessionLogger logger, DeviceConfig config, string operation, UsbIpCommandResult result)
    {
        var details = FormatCommandOutput(result);
        logger.Log(
            result.ExitCode == 0 ? LogCategory.ConnectionInfo : LogCategory.ConnectionError,
            string.IsNullOrWhiteSpace(details)
                ? $"{operation}: код {result.ExitCode}."
                : $"{operation}: код {result.ExitCode}. {details}",
            config.Id,
            config.Name);
    }

    private static string FormatCommandOutput(UsbIpCommandResult result)
    {
        var output = string.Join(
            " ",
            new[] { result.StandardOutput.Trim(), result.StandardError.Trim() }.Where(static part => part.Length > 0));

        return output.Length == 0 ? string.Empty : output;
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
        }
    }

    private sealed record UsbIpCommandResult(int ExitCode, string StandardOutput, string StandardError);
}
