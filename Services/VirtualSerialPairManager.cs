using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Ports;
using DeviceEmulator.Models;

namespace DeviceEmulator.Services;

public static class VirtualSerialPairManager
{
    private const int ErrorElevationRequired = 740;
    private const int ErrorCancelled = 1223;
    private const int SetupTimeoutMilliseconds = 30000;
    private const int PortAppearanceTimeoutMilliseconds = 5000;

    public static void EnsurePairIfRequested(DeviceConfig config, SessionLogger logger)
    {
        if (config.Type != DeviceConnectionType.Com || !config.CreateVirtualSerialPair)
        {
            return;
        }

        var emulatorEndpoint = EndpointParser.ParseSerialEndpoint(config.RequestEndpoint);
        var peerEndpoint = EndpointParser.ParseSerialEndpoint(config.VirtualSerialPeerEndpoint);

        if (string.Equals(emulatorEndpoint.PortName, peerEndpoint.PortName, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Для виртуальной COM-пары укажите два разных порта.");
        }

        var setupcPath = FindSetupcPath();
        if (setupcPath is null)
        {
            throw new InvalidOperationException(
                "Автоматическое создание виртуальной COM-пары требует установленного драйвера com0com. " +
                "Установите com0com, затем повторите запуск соединения, или снимите флажок виртуальной пары и выберите существующий COM-порт.");
        }

        if (PortsExist(emulatorEndpoint.PortName, peerEndpoint.PortName))
        {
            logger.Log(
                LogCategory.ConnectionInfo,
                $"COM: виртуальная пара {emulatorEndpoint.PortName} <-> {peerEndpoint.PortName} уже доступна.",
                config.Id,
                config.Name);
            return;
        }

        logger.Log(
            LogCategory.ConnectionInfo,
            $"COM: создание виртуальной пары {emulatorEndpoint.PortName} <-> {peerEndpoint.PortName} через com0com. Windows может запросить права администратора.",
            config.Id,
            config.Name);

        var result = RunSetupcInstall(setupcPath, emulatorEndpoint.PortName, peerEndpoint.PortName);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"com0com не смог создать пару {emulatorEndpoint.PortName} <-> {peerEndpoint.PortName}. {FormatSetupOutput(result)}");
        }

        if (!WaitForPorts(emulatorEndpoint.PortName, peerEndpoint.PortName))
        {
            throw new InvalidOperationException(
                $"Пара {emulatorEndpoint.PortName} <-> {peerEndpoint.PortName} была создана, но порты не появились в системе за время ожидания.");
        }

        logger.Log(
            LogCategory.ConnectionInfo,
            $"COM: виртуальная пара {emulatorEndpoint.PortName} <-> {peerEndpoint.PortName} создана через com0com.",
            config.Id,
            config.Name);
    }

    private static bool PortsExist(string firstPortName, string secondPortName)
    {
        var ports = SerialPort.GetPortNames().ToHashSet(StringComparer.OrdinalIgnoreCase);
        return ports.Contains(firstPortName) && ports.Contains(secondPortName);
    }

    private static bool WaitForPorts(string firstPortName, string secondPortName)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(PortAppearanceTimeoutMilliseconds);
        while (DateTime.UtcNow < deadline)
        {
            if (PortsExist(firstPortName, secondPortName))
            {
                return true;
            }

            Thread.Sleep(250);
        }

        return PortsExist(firstPortName, secondPortName);
    }

    private static string? FindSetupcPath()
    {
        foreach (var candidate in GetSetupcCandidates())
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
            }
        }

        return null;
    }

    private static IEnumerable<string> GetSetupcCandidates()
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            yield return Path.Combine(directory.Trim(), "setupc.exe");
        }

        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (!string.IsNullOrWhiteSpace(programFilesX86))
        {
            yield return Path.Combine(programFilesX86, "com0com", "setupc.exe");
        }

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(programFiles))
        {
            yield return Path.Combine(programFiles, "com0com", "setupc.exe");
        }
    }

    private static SetupcResult RunSetupcInstall(string setupcPath, string firstPortName, string secondPortName)
    {
        string[] primaryArguments =
        [
            "install",
            "0",
            $"PortName={firstPortName}",
            $"PortName={secondPortName}"
        ];
        string[] fallbackArguments =
        [
            "install",
            $"PortName={firstPortName}",
            $"PortName={secondPortName}"
        ];

        var primaryResult = RunSetupc(setupcPath, primaryArguments);
        if (primaryResult.ExitCode == 0)
        {
            return primaryResult;
        }

        if (primaryResult.RequiresElevation)
        {
            return RunSetupcInstallElevated(setupcPath, primaryArguments, fallbackArguments);
        }

        var fallbackResult = RunSetupc(setupcPath, fallbackArguments);
        if (fallbackResult.ExitCode == 0)
        {
            return fallbackResult;
        }

        if (fallbackResult.RequiresElevation)
        {
            return RunSetupcInstallElevated(setupcPath, primaryArguments, fallbackArguments);
        }

        return new SetupcResult(
            fallbackResult.ExitCode,
            primaryResult.StandardOutput + Environment.NewLine + fallbackResult.StandardOutput,
            primaryResult.StandardError + Environment.NewLine + fallbackResult.StandardError);
    }

    private static SetupcResult RunSetupcInstallElevated(
        string setupcPath,
        string[] primaryArguments,
        string[] fallbackArguments)
    {
        var primaryResult = RunSetupcElevated(setupcPath, primaryArguments);
        if (primaryResult.ExitCode == 0)
        {
            return primaryResult;
        }

        var fallbackResult = RunSetupcElevated(setupcPath, fallbackArguments);
        if (fallbackResult.ExitCode == 0)
        {
            return fallbackResult;
        }

        return new SetupcResult(
            fallbackResult.ExitCode,
            primaryResult.StandardOutput + Environment.NewLine + fallbackResult.StandardOutput,
            primaryResult.StandardError + Environment.NewLine + fallbackResult.StandardError);
    }

    private static SetupcResult RunSetupc(string setupcPath, params string[] arguments)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo(setupcPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        foreach (var argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        try
        {
            process.Start();
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorElevationRequired)
        {
            return new SetupcResult(ErrorElevationRequired, string.Empty, ex.Message, RequiresElevation: true);
        }
        catch (Win32Exception ex)
        {
            return new SetupcResult(ex.NativeErrorCode, string.Empty, ex.Message);
        }

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        if (!process.WaitForExit(SetupTimeoutMilliseconds))
        {
            try
            {
                process.Kill();
                process.WaitForExit();
            }
            catch
            {
            }

            return new SetupcResult(
                -1,
                ReadCompletedOutput(stdoutTask),
                "Время ожидания setupc.exe истекло. " + ReadCompletedOutput(stderrTask));
        }

        var stdout = stdoutTask.GetAwaiter().GetResult();
        var stderr = stderrTask.GetAwaiter().GetResult();

        return new SetupcResult(process.ExitCode, stdout, stderr);
    }

    private static SetupcResult RunSetupcElevated(string setupcPath, params string[] arguments)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo(setupcPath)
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetDirectoryName(setupcPath) ?? string.Empty,
            Arguments = JoinArguments(arguments)
        };

        try
        {
            if (!process.Start())
            {
                return new SetupcResult(-1, string.Empty, "Не удалось запустить setupc.exe с правами администратора.");
            }
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return new SetupcResult(ErrorCancelled, string.Empty, "Запрос прав администратора был отменен.");
        }
        catch (Win32Exception ex)
        {
            return new SetupcResult(ex.NativeErrorCode, string.Empty, ex.Message);
        }

        if (!process.WaitForExit(SetupTimeoutMilliseconds))
        {
            try
            {
                process.Kill();
                process.WaitForExit();
            }
            catch
            {
            }

            return new SetupcResult(-1, string.Empty, "Время ожидания setupc.exe с правами администратора истекло.");
        }

        return new SetupcResult(
            process.ExitCode,
            string.Empty,
            $"setupc.exe был запущен с правами администратора. Код выхода: {process.ExitCode}.");
    }

    private static string JoinArguments(IEnumerable<string> arguments)
    {
        return string.Join(" ", arguments.Select(QuoteArgument));
    }

    private static string QuoteArgument(string argument)
    {
        if (!argument.Any(char.IsWhiteSpace) && !argument.Contains('"'))
        {
            return argument;
        }

        return "\"" + argument.Replace("\"", "\\\"") + "\"";
    }

    private static string ReadCompletedOutput(Task<string> outputTask)
    {
        return outputTask.IsCompletedSuccessfully
            ? outputTask.Result
            : string.Empty;
    }

    private static string FormatSetupOutput(SetupcResult result)
    {
        var output = string.Join(
            " ",
            new[]
            {
                result.StandardOutput.Trim(),
                result.StandardError.Trim()
            }.Where(text => !string.IsNullOrWhiteSpace(text)));

        if (string.IsNullOrWhiteSpace(output))
        {
            output = $"Код выхода setupc.exe: {result.ExitCode}.";
        }

        return output.Length <= 1200 ? output : output[..1200] + "...";
    }

    private sealed record SetupcResult(
        int ExitCode,
        string StandardOutput,
        string StandardError,
        bool RequiresElevation = false);
}
