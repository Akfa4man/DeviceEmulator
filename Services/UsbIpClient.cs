using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using DeviceEmulator.Models;
using Microsoft.Win32;

namespace DeviceEmulator.Services;

public static class UsbIpClient
{
    private const string UsbIpExecutableName = "usbip.exe";
    private const int CommandTimeoutMilliseconds = 20000;
    private static readonly Regex PortRegex = new(@"\bport\s+(\d+)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static async Task<int?> AttachAsync(string busId, SessionLogger logger, DeviceConfig config)
    {
        var executable = FindUsbIpExecutable()
            ?? throw new InvalidOperationException(
                "usbip.exe не найден. Установите USBip 3.x для Windows. Приложение проверяет PATH, " +
                "реестр установки, USBIP_EXE, USBIP_HOME и USBIP_ROOT.");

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
        var seenCandidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var candidate in EnumerateUsbIpExecutableCandidates())
        {
            if (!seenCandidates.Add(candidate))
            {
                continue;
            }

            var executable = ResolveUsbIpExecutableCandidate(candidate);
            if (executable is not null)
            {
                return executable;
            }
        }

        return null;
    }

    private static IEnumerable<string> EnumerateUsbIpExecutableCandidates()
    {
        foreach (var variableName in new[] { "USBIP_EXE", "USBIP_HOME", "USBIP_ROOT" })
        {
            foreach (var value in GetEnvironmentValues(variableName))
            {
                yield return value;
            }
        }

        foreach (var directory in GetPathDirectories())
        {
            yield return Path.Combine(directory, UsbIpExecutableName);
        }

        foreach (var candidate in EnumerateAppPathCandidates())
        {
            yield return candidate;
        }

        foreach (var candidate in EnumerateInstalledProgramCandidates())
        {
            yield return candidate;
        }

        yield return Path.Combine(AppContext.BaseDirectory, UsbIpExecutableName);

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        foreach (var baseDirectory in new[] { programFiles, programFilesX86 })
        {
            if (string.IsNullOrWhiteSpace(baseDirectory))
            {
                continue;
            }

            foreach (var installDirectoryName in new[] { "USBip", "usbip", "USBip-Win", "usbip-win2" })
            {
                yield return Path.Combine(baseDirectory, installDirectoryName, UsbIpExecutableName);
                yield return Path.Combine(baseDirectory, installDirectoryName, "bin", UsbIpExecutableName);
            }
        }
    }

    private static IEnumerable<string> GetEnvironmentValues(string variableName)
    {
        foreach (var target in new[]
                 {
                     EnvironmentVariableTarget.Process,
                     EnvironmentVariableTarget.User,
                     EnvironmentVariableTarget.Machine
                 })
        {
            string? value;
            try
            {
                value = Environment.GetEnvironmentVariable(variableName, target);
            }
            catch
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(value))
            {
                yield return value;
            }
        }
    }

    private static IEnumerable<string> GetPathDirectories()
    {
        return GetEnvironmentValues("PATH")
            .SelectMany(static value => value.Split(
                Path.PathSeparator,
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    private static IEnumerable<string> EnumerateAppPathCandidates()
    {
        foreach (var root in OpenRegistryRoots())
        {
            using (root)
            using (var appPath = root.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{UsbIpExecutableName}"))
            {
                if (appPath is null)
                {
                    continue;
                }

                if (appPath.GetValue(null) is string defaultValue)
                {
                    yield return defaultValue;
                }

                if (appPath.GetValue("Path") is string pathValue)
                {
                    yield return pathValue;
                }
            }
        }
    }

    private static IEnumerable<string> EnumerateInstalledProgramCandidates()
    {
        foreach (var root in OpenRegistryRoots())
        {
            using (root)
            using (var uninstall = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"))
            {
                if (uninstall is null)
                {
                    continue;
                }

                foreach (var subKeyName in uninstall.GetSubKeyNames())
                {
                    using var subKey = uninstall.OpenSubKey(subKeyName);
                    if (subKey is null)
                    {
                        continue;
                    }

                    var displayName = subKey.GetValue("DisplayName") as string;
                    if (displayName?.Contains("usbip", StringComparison.OrdinalIgnoreCase) != true
                        && displayName?.Contains("USB/IP", StringComparison.OrdinalIgnoreCase) != true)
                    {
                        continue;
                    }

                    if (subKey.GetValue("InstallLocation") is string installLocation)
                    {
                        yield return installLocation;
                    }

                    if (subKey.GetValue("DisplayIcon") is string displayIcon)
                    {
                        yield return displayIcon;
                    }
                }
            }
        }
    }

    private static IEnumerable<RegistryKey> OpenRegistryRoots()
    {
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                RegistryKey? root;
                try
                {
                    root = RegistryKey.OpenBaseKey(hive, view);
                }
                catch
                {
                    continue;
                }

                yield return root;
            }
        }
    }

    private static string? ResolveUsbIpExecutableCandidate(string candidate)
    {
        var normalized = NormalizePathLikeValue(candidate);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return null;
        }

        if (Directory.Exists(normalized))
        {
            return new[]
                {
                    Path.Combine(normalized, UsbIpExecutableName),
                    Path.Combine(normalized, "bin", UsbIpExecutableName)
                }
                .FirstOrDefault(File.Exists);
        }

        if (File.Exists(normalized)
            && string.Equals(Path.GetFileName(normalized), UsbIpExecutableName, StringComparison.OrdinalIgnoreCase))
        {
            return Path.GetFullPath(normalized);
        }

        var parent = Path.GetDirectoryName(normalized);
        if (!string.IsNullOrWhiteSpace(parent))
        {
            var sibling = Path.Combine(parent, UsbIpExecutableName);
            if (File.Exists(sibling))
            {
                return Path.GetFullPath(sibling);
            }
        }

        return null;
    }

    private static string NormalizePathLikeValue(string value)
    {
        var text = Environment.ExpandEnvironmentVariables(value.Trim());
        if (text.Length == 0)
        {
            return string.Empty;
        }

        if (text[0] == '"')
        {
            var quoteEnd = text.IndexOf('"', 1);
            if (quoteEnd > 1)
            {
                text = text[1..quoteEnd];
            }
        }
        else
        {
            var exeIndex = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exeIndex >= 0)
            {
                text = text[..(exeIndex + 4)];
            }
            else
            {
                var commaIndex = text.IndexOf(',');
                if (commaIndex >= 0)
                {
                    text = text[..commaIndex];
                }
            }
        }

        return text.Trim().Trim('"');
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
