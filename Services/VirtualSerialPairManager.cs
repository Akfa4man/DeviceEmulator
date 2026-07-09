using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Ports;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DeviceEmulator.Models;
using Microsoft.Win32;

namespace DeviceEmulator.Services;

public static class VirtualSerialPairManager
{
    private const int ErrorElevationRequired = 740;
    private const int ErrorCancelled = 1223;
    private const int SetupTimeoutMilliseconds = 30000;
    private const int PortAppearanceTimeoutMilliseconds = 5000;
    private static readonly Regex CncPortLineRegex = new(@"\b(?<cnc>CNC[AB]\d+)\s+PortName=(?<port>COM\d+)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static void CreatePairForConfig(DeviceConfig config, SessionLogger logger)
    {
        if (config.Type != DeviceConnectionType.Com || !config.CreateVirtualSerialPair)
        {
            return;
        }

        var emulatorEndpoint = EndpointParser.ParseSerialEndpoint(config.RequestEndpoint);
        var peerEndpoint = EndpointParser.ParseSerialEndpoint(config.VirtualSerialPeerEndpoint);
        var emulatorPortName = emulatorEndpoint.PortName;
        var peerPortName = peerEndpoint.PortName;

        if (string.Equals(emulatorPortName, peerPortName, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Для виртуальной COM-пары укажите два разных порта.");
        }

        var setupcPath = FindSetupcPath();
        if (setupcPath is null)
        {
            throw new InvalidOperationException(
                "Автоматическое создание виртуальной COM-пары требует установленного драйвера com0com. " +
                "Установите com0com, затем повторите добавление соединения.");
        }

        EnsurePortsCanBeCreatedWithElevatedPowerShell(emulatorPortName, peerPortName);

        logger.Log(
            LogCategory.ConnectionInfo,
            $"COM: создание виртуальной пары {emulatorPortName} <-> {peerPortName} через cmd/com0com.",
            config.Id,
            config.Name);

        var createResult = RunElevatedCmdInCom0com(
            BuildCreatePairCommand(emulatorEndpoint, peerEndpoint, config));
        if (createResult.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"com0com не смог создать пару {emulatorPortName} <-> {peerPortName}. {FormatCommandOutput(createResult)}");
        }

        var createdPorts = ParseCncPortNames(createResult.StandardOutput, emulatorPortName, peerPortName);
        if (createdPorts.RequestCncName is null || createdPorts.PeerCncName is null)
        {
            var listResult = RunSetupcWithOutput(setupcPath, "list");
            if (listResult.ExitCode == 0)
            {
                createdPorts = ParseCncPortNames(listResult.StandardOutput, emulatorPortName, peerPortName);
            }
        }

        if (createdPorts.RequestCncName is null || createdPorts.PeerCncName is null)
        {
            throw new InvalidOperationException(
                $"Пара {emulatorPortName} <-> {peerPortName} была создана, но приложение не смогло определить внутренние имена CNCA/CNCB.");
        }

        config.VirtualSerialRequestCncName = createdPorts.RequestCncName;
        config.VirtualSerialPeerCncName = createdPorts.PeerCncName;

        if (!WaitForPorts(emulatorPortName, peerPortName))
        {
            RemovePairIfRequested(config, logger);
            throw new InvalidOperationException(
                $"com0com создал пару, но Windows не показала порты {emulatorPortName} <-> {peerPortName}. " +
                "Пара удалена; выберите другие номера COM и повторите добавление.");
        }

        logger.Log(
            LogCategory.ConnectionInfo,
            $"COM: создана пара {createdPorts.RequestCncName}={emulatorPortName}, {createdPorts.PeerCncName}={peerPortName}.",
            config.Id,
            config.Name);
    }

    public static bool RemovePairIfRequested(DeviceConfig config, SessionLogger logger)
    {
        if (config.Type != DeviceConnectionType.Com || !config.CreateVirtualSerialPair)
        {
            return true;
        }

        try
        {
            var emulatorEndpoint = EndpointParser.ParseSerialEndpoint(config.RequestEndpoint);
            var peerEndpoint = EndpointParser.ParseSerialEndpoint(config.VirtualSerialPeerEndpoint);

            var requestCncName = config.VirtualSerialRequestCncName;
            var peerCncName = config.VirtualSerialPeerCncName;

            if (string.IsNullOrWhiteSpace(requestCncName) || string.IsNullOrWhiteSpace(peerCncName))
            {
                var setupcPath = FindSetupcPath();
                if (setupcPath is not null)
                {
                    var listResult = RunSetupcWithOutput(setupcPath, "list");
                    if (listResult.ExitCode == 0)
                    {
                        var cncNames = ParseCncPortNames(listResult.StandardOutput, emulatorEndpoint.PortName, peerEndpoint.PortName);
                        requestCncName = cncNames.RequestCncName ?? string.Empty;
                        peerCncName = cncNames.PeerCncName ?? string.Empty;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(requestCncName) || string.IsNullOrWhiteSpace(peerCncName))
            {
                logger.Log(
                    LogCategory.ConnectionError,
                    $"COM: не удалось удалить виртуальную пару {emulatorEndpoint.PortName} <-> {peerEndpoint.PortName}: внутренние имена CNCA/CNCB не найдены.",
                    config.Id,
                    config.Name);
                return false;
            }

            var pairNumber = GetPairNumberForRemoval(requestCncName, peerCncName);
            if (pairNumber is null)
            {
                logger.Log(
                    LogCategory.ConnectionError,
                    $"COM: не удалось удалить виртуальную пару {emulatorEndpoint.PortName} <-> {peerEndpoint.PortName}: не удалось определить номер группы из {requestCncName}/{peerCncName}.",
                    config.Id,
                    config.Name);
                return false;
            }

            logger.Log(
                LogCategory.ConnectionInfo,
                $"COM: удаление виртуальной пары #{pairNumber} ({requestCncName}={emulatorEndpoint.PortName}, {peerCncName}={peerEndpoint.PortName}).",
                config.Id,
                config.Name);

            var removeResult = RunElevatedCmdInCom0com(
                $"setupc.exe remove {pairNumber.Value.ToString(CultureInfo.InvariantCulture)}");
            if (removeResult.ExitCode != 0)
            {
                logger.Log(
                    LogCategory.ConnectionError,
                    $"COM: com0com не смог удалить пару {emulatorEndpoint.PortName} <-> {peerEndpoint.PortName}. {FormatCommandOutput(removeResult)}",
                    config.Id,
                    config.Name);
                return false;
            }

            if (!WaitForPortsRemoved(emulatorEndpoint.PortName, peerEndpoint.PortName))
            {
                logger.Log(
                    LogCategory.ConnectionError,
                    $"COM: команда удаления выполнена, но порты {emulatorEndpoint.PortName} <-> {peerEndpoint.PortName} все еще видны в системе.",
                    config.Id,
                    config.Name);
                return false;
            }

            logger.Log(
                LogCategory.ConnectionInfo,
                $"COM: виртуальная пара {emulatorEndpoint.PortName} <-> {peerEndpoint.PortName} удалена.",
                config.Id,
                config.Name);
            return true;
        }
        catch (Exception ex)
        {
            logger.Log(
                LogCategory.ConnectionError,
                $"COM: ошибка удаления виртуальной пары: {ex.Message}",
                config.Id,
                config.Name);
            return false;
        }
    }

    public static void EnablePortsIfRequested(DeviceConfig config, SessionLogger logger)
    {
        SetPortsEnabledIfRequested(config, logger, enable: true);
    }

    public static void DisablePortsIfRequested(DeviceConfig config, SessionLogger logger)
    {
        SetPortsEnabledIfRequested(config, logger, enable: false);
    }

    public static void RestartPortsIfRequested(DeviceConfig config, SessionLogger logger)
    {
        if (config.Type != DeviceConnectionType.Com || !config.CreateVirtualSerialPair)
        {
            return;
        }

        var ports = GetConfiguredComPorts(config).ToList();
        if (ports.Count == 0)
        {
            return;
        }

        var script = BuildPnPPortsScript(ports, "restart");
        var result = RunElevatedPowerShellScript(script);
        LogCommandResult(logger, config, "COM: перезагрузка портов", result);
    }

    private static void SetPortsEnabledIfRequested(DeviceConfig config, SessionLogger logger, bool enable)
    {
        if (config.Type != DeviceConnectionType.Com || !config.CreateVirtualSerialPair)
        {
            return;
        }

        var ports = GetConfiguredComPorts(config).ToList();
        if (ports.Count == 0)
        {
            return;
        }

        var script = BuildPnPPortsScript(ports, enable ? "enable" : "disable");
        var result = RunElevatedPowerShellScript(script);
        LogCommandResult(logger, config, enable ? "COM: включение портов" : "COM: отключение портов", result);
        if (enable && result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Не удалось включить COM-порты. {FormatCommandOutput(result)}");
        }
    }

    private static void EnsurePortsCanBeCreatedWithElevatedPowerShell(params string[] portNames)
    {
        var script = BuildPortAvailabilityScript(portNames);
        var result = RunElevatedPowerShellScript(script);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Не удалось проверить COM-порты. {FormatCommandOutput(result)}");
        }

        var unavailablePorts = new List<UnavailableComPort>();
        foreach (var line in result.StandardOutput.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Trim().Split('|');
            if (parts.Length != 3)
            {
                continue;
            }

            var portName = parts[0];
            var visibleFree = bool.TryParse(parts[1], out var parsedVisibleFree) && parsedVisibleFree;
            var reserved = bool.TryParse(parts[2], out var parsedReserved) && parsedReserved;
            var reasons = new List<string>();

            if (!visibleFree)
            {
                reasons.Add("порт уже существует в системе");
            }

            if (reserved)
            {
                reasons.Add("номер зарезервирован Windows");
            }

            if (reasons.Count > 0)
            {
                unavailablePorts.Add(new UnavailableComPort(portName, string.Join(", ", reasons)));
            }
        }

        if (unavailablePorts.Count == 0)
        {
            return;
        }

        var details = string.Join("; ", unavailablePorts.Select(port => $"{port.PortName}: {port.Reason}"));
        throw new InvalidOperationException($"Нельзя создать виртуальную COM-пару: {details}.");
    }

    private static string BuildPortAvailabilityScript(IEnumerable<string> portNames)
    {
        var checks = new List<string>();
        foreach (var portName in portNames)
        {
            var portNumber = ParseComPortNumber(portName);
            checks.Add($$"""
$portName = "{{portName}}"
$visibleFree = -not ([System.IO.Ports.SerialPort]::GetPortNames() -contains $portName)
$port = {{portNumber}}
$path = "HKLM:\SYSTEM\CurrentControlSet\Control\COM Name Arbiter"
$comdb = (Get-ItemProperty -Path $path -Name ComDB).ComDB
$index = $port - 1
$byteIndex = [math]::Floor($index / 8)
$bitIndex = $index % 8
if ($byteIndex -ge $comdb.Length) {
    $reserved = $false
} else {
    $reserved = (($comdb[$byteIndex] -band (1 -shl $bitIndex)) -ne 0)
}
Write-Output "$portName|$visibleFree|$reserved"
""");
        }

        return string.Join(Environment.NewLine, checks);
    }

    private static string BuildCreatePairCommand(SerialEndpoint emulatorEndpoint, SerialEndpoint peerEndpoint, DeviceConfig config)
    {
        var modeParameters = BuildModeParameters(config);
        return string.Join(
            " && ",
            $"setupc.exe install PortName={emulatorEndpoint.PortName} PortName={peerEndpoint.PortName}",
            $"mode {emulatorEndpoint.PortName} {modeParameters}",
            $"mode {peerEndpoint.PortName} {modeParameters}");
    }

    private static string BuildModeParameters(DeviceConfig config)
    {
        var baudRate = EndpointParser.ParseSerialEndpoint(config.RequestEndpoint).BaudRate;
        return $"BAUD={baudRate} PARITY={GetModeParity(config.SerialParity)} DATA={config.SerialDataBits} STOP={GetModeStopBits(config.SerialStopBits)}";
    }

    private static string GetModeParity(Parity parity)
    {
        return parity switch
        {
            Parity.None => "N",
            Parity.Even => "E",
            Parity.Odd => "O",
            Parity.Mark => "M",
            Parity.Space => "S",
            _ => "N"
        };
    }

    private static string GetModeStopBits(StopBits stopBits)
    {
        return stopBits switch
        {
            StopBits.One => "1",
            StopBits.OnePointFive => "1.5",
            StopBits.Two => "2",
            _ => "1"
        };
    }

    private static (string? RequestCncName, string? PeerCncName) ParseCncPortNames(
        string output,
        string requestPortName,
        string peerPortName)
    {
        string? requestCncName = null;
        string? peerCncName = null;

        foreach (Match match in CncPortLineRegex.Matches(output))
        {
            var cncName = match.Groups["cnc"].Value;
            var portName = match.Groups["port"].Value;

            if (string.Equals(portName, requestPortName, StringComparison.OrdinalIgnoreCase))
            {
                requestCncName = cncName;
            }
            else if (string.Equals(portName, peerPortName, StringComparison.OrdinalIgnoreCase))
            {
                peerCncName = cncName;
            }
        }

        return (requestCncName, peerCncName);
    }

    private static int? GetPairNumberForRemoval(string requestCncName, string peerCncName)
    {
        var requestPairNumber = ParseCncPairNumber(requestCncName);
        var peerPairNumber = ParseCncPairNumber(peerCncName);

        if (requestPairNumber is null
            || peerPairNumber is null
            || requestPairNumber.Value != peerPairNumber.Value)
        {
            return null;
        }

        return requestPairNumber.Value;
    }

    private static int? ParseCncPairNumber(string cncName)
    {
        var match = Regex.Match(cncName.Trim(), @"^CNC[AB](?<pair>\d+)$", RegexOptions.IgnoreCase);
        return match.Success
            && int.TryParse(match.Groups["pair"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var pairNumber)
            ? pairNumber
            : null;
    }

    private static IEnumerable<string> GetConfiguredComPorts(DeviceConfig config)
    {
        if (!string.IsNullOrWhiteSpace(config.RequestEndpoint))
        {
            yield return EndpointParser.ParseSerialEndpoint(config.RequestEndpoint).PortName;
        }

        if (!string.IsNullOrWhiteSpace(config.VirtualSerialPeerEndpoint))
        {
            yield return EndpointParser.ParseSerialEndpoint(config.VirtualSerialPeerEndpoint).PortName;
        }
    }

    private static string BuildPnPPortsScript(IEnumerable<string> ports, string action)
    {
        var portsLiteral = string.Join(", ", ports.Select(port => QuotePowerShellString(port)));
        var command = action switch
        {
            "enable" => "enable-pnpdevice -instanceid $device.instanceid -confirm:$false; write-host \"$port включен\"",
            "disable" => "disable-pnpdevice -instanceid $device.instanceid -confirm:$false; write-host \"$port отключен\"",
            "restart" => "disable-pnpdevice -instanceid $device.instanceid -confirm:$false; start-sleep -seconds 2; enable-pnpdevice -instanceid $device.instanceid -confirm:$false; write-host \"$port перезагружен\"",
            _ => throw new NotSupportedException($"Действие {action} не поддерживается.")
        };

        return $$"""
$ports = @({{portsLiteral}})

foreach ($port in $ports) {
    $device = get-pnpdevice -class ports | where-object {
        $_.friendlyname -match "\($port\)"
    }

    if ($device) {
        {{command}}
    } else {
        write-host "$port не найден"
    }
}
""";
    }

    private static bool PortsExist(string firstPortName, string secondPortName)
    {
        var ports = SerialPort.GetPortNames().ToHashSet(StringComparer.OrdinalIgnoreCase);
        return ports.Contains(firstPortName) && ports.Contains(secondPortName);
    }

    private static bool AnyPortExists(string firstPortName, string secondPortName)
    {
        var ports = SerialPort.GetPortNames().ToHashSet(StringComparer.OrdinalIgnoreCase);
        return ports.Contains(firstPortName) || ports.Contains(secondPortName);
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

    private static bool WaitForPortsRemoved(string firstPortName, string secondPortName)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(PortAppearanceTimeoutMilliseconds);
        while (DateTime.UtcNow < deadline)
        {
            if (!AnyPortExists(firstPortName, secondPortName))
            {
                return true;
            }

            Thread.Sleep(250);
        }

        return !AnyPortExists(firstPortName, secondPortName);
    }

    private static int ParseComPortNumber(string portName)
    {
        var portNumber = TryParseComPortNumber(portName);
        if (portNumber is null)
        {
            throw new InvalidOperationException($"COM-порт должен иметь формат COM<number>, например COM5. Получено: {portName}.");
        }

        return portNumber.Value;
    }

    private static int? TryParseComPortNumber(string portName)
    {
        var trimmed = portName.Trim();
        if (!trimmed.StartsWith("COM", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var numberText = trimmed[3..];
        return int.TryParse(numberText, NumberStyles.None, CultureInfo.InvariantCulture, out var portNumber)
            && portNumber > 0
            ? portNumber
            : null;
    }

    private static string? FindSetupcPath()
    {
        foreach (var candidate in GetSetupcCandidates().Distinct(StringComparer.OrdinalIgnoreCase))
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
        foreach (var candidate in GetSetupcCandidatesFromRegistry())
        {
            yield return candidate;
        }

        var com0comHome = Environment.GetEnvironmentVariable("COM0COM_HOME");
        if (!string.IsNullOrWhiteSpace(com0comHome))
        {
            foreach (var candidate in GetSetupcCandidatesFromDirectory(com0comHome))
            {
                yield return candidate;
            }
        }

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var candidate in GetSetupcCandidatesFromDirectory(directory.Trim()))
            {
                yield return candidate;
            }
        }

        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (!string.IsNullOrWhiteSpace(programFilesX86))
        {
            foreach (var candidate in GetSetupcCandidatesFromDirectory(Path.Combine(programFilesX86, "com0com")))
            {
                yield return candidate;
            }
        }

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(programFiles))
        {
            foreach (var candidate in GetSetupcCandidatesFromDirectory(Path.Combine(programFiles, "com0com")))
            {
                yield return candidate;
            }
        }
    }

    private static IEnumerable<string> GetSetupcCandidatesFromRegistry()
    {
        var candidates = new List<string>();
        var views = Environment.Is64BitOperatingSystem
            ? new[] { RegistryView.Registry64, RegistryView.Registry32 }
            : new[] { RegistryView.Default };
        var hives = new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser };

        foreach (var hive in hives)
        {
            foreach (var view in views)
            {
                AddSetupcCandidatesFromUninstallRegistry(candidates, hive, view);
            }
        }

        return candidates;
    }

    private static void AddSetupcCandidatesFromUninstallRegistry(
        ICollection<string> candidates,
        RegistryHive hive,
        RegistryView view)
    {
        const string uninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var uninstallKey = baseKey.OpenSubKey(uninstallPath);
            if (uninstallKey is null)
            {
                return;
            }

            foreach (var subKeyName in uninstallKey.GetSubKeyNames())
            {
                using var appKey = uninstallKey.OpenSubKey(subKeyName);
                if (appKey is null)
                {
                    continue;
                }

                var displayName = appKey.GetValue("DisplayName") as string;
                if (!ContainsCom0com(displayName) && !ContainsCom0com(subKeyName))
                {
                    continue;
                }

                AddSetupcCandidatesFromDirectory(candidates, appKey.GetValue("InstallLocation") as string);
                AddSetupcCandidatesFromCommand(candidates, appKey.GetValue("DisplayIcon") as string);
                AddSetupcCandidatesFromCommand(candidates, appKey.GetValue("UninstallString") as string);
                AddSetupcCandidatesFromCommand(candidates, appKey.GetValue("QuietUninstallString") as string);
            }
        }
        catch
        {
        }
    }

    private static bool ContainsCom0com(string? value)
    {
        return value?.Contains("com0com", StringComparison.OrdinalIgnoreCase) == true;
    }

    private static IEnumerable<string> GetSetupcCandidatesFromDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            yield break;
        }

        yield return Path.Combine(directory.Trim().Trim('"'), "setupc.exe");
    }

    private static void AddSetupcCandidatesFromDirectory(ICollection<string> candidates, string? directory)
    {
        foreach (var candidate in GetSetupcCandidatesFromDirectory(directory ?? string.Empty))
        {
            candidates.Add(candidate);
        }
    }

    private static void AddSetupcCandidatesFromCommand(ICollection<string> candidates, string? command)
    {
        var executablePath = ExtractExecutablePath(command);
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return;
        }

        if (string.Equals(Path.GetFileName(executablePath), "setupc.exe", StringComparison.OrdinalIgnoreCase))
        {
            candidates.Add(executablePath);
            return;
        }

        var directory = Path.GetDirectoryName(executablePath);
        AddSetupcCandidatesFromDirectory(candidates, directory);
    }

    private static string? ExtractExecutablePath(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return null;
        }

        var trimmed = command.Trim();
        if (trimmed.StartsWith('"'))
        {
            var closingQuoteIndex = trimmed.IndexOf('"', 1);
            return closingQuoteIndex > 1
                ? trimmed[1..closingQuoteIndex]
                : null;
        }

        var exeIndex = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIndex >= 0)
        {
            return trimmed[..(exeIndex + 4)].Trim().TrimEnd(',');
        }

        return Directory.Exists(trimmed) ? null : trimmed;
    }

    private static SetupcResult RunSetupcWithOutput(string setupcPath, params string[] arguments)
    {
        var result = RunSetupc(setupcPath, arguments);
        return result.RequiresElevation
            ? RunSetupcElevatedWithOutput(setupcPath, arguments)
            : result;
    }

    private static SetupcResult RunSetupcElevatedWithOutput(string setupcPath, params string[] arguments)
    {
        var outputFile = Path.Combine(Path.GetTempPath(), $"DeviceEmulator_com0com_{Guid.NewGuid():N}.txt");
        try
        {
            var result = RunSetupcViaElevatedPowerShellWithOutput(setupcPath, outputFile, arguments);
            var output = File.Exists(outputFile)
                ? File.ReadAllText(outputFile)
                : string.Empty;

            return result with
            {
                StandardOutput = string.Join(
                    Environment.NewLine,
                    new[] { output.Trim(), result.StandardOutput.Trim() }
                        .Where(text => !string.IsNullOrWhiteSpace(text)))
            };
        }
        finally
        {
            try
            {
                if (File.Exists(outputFile))
                {
                    File.Delete(outputFile);
                }
            }
            catch
            {
            }
        }
    }

    private static SetupcResult RunSetupcViaElevatedPowerShellWithOutput(
        string setupcPath,
        string outputFile,
        params string[] arguments)
    {
        var command = string.Join(
            " ",
            new[]
            {
                "&",
                QuotePowerShellString(setupcPath)
            }.Concat(arguments.Select(QuotePowerShellString)));
        command = $"{command} *> {QuotePowerShellString(outputFile)}; exit $LASTEXITCODE";

        using var process = new Process();
        process.StartInfo = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -Command {QuoteArgument(command)}"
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

        return new SetupcResult(process.ExitCode, string.Empty, string.Empty);
    }

    private static SetupcResult RunElevatedPowerShellScript(string script)
    {
        var scriptFile = Path.Combine(Path.GetTempPath(), $"DeviceEmulator_admin_{Guid.NewGuid():N}.ps1");
        var outputFile = Path.Combine(Path.GetTempPath(), $"DeviceEmulator_admin_{Guid.NewGuid():N}.txt");

        try
        {
            var wrappedScript = $$"""
$ErrorActionPreference = 'Stop'
try {
    & {
{{script}}
    } *>&1 | Out-File -FilePath {{QuotePowerShellString(outputFile)}} -Encoding UTF8
    if ($global:LASTEXITCODE -is [int] -and $global:LASTEXITCODE -ne 0) {
        exit $global:LASTEXITCODE
    }

    exit 0
} catch {
    $_ | Out-String | Out-File -FilePath {{QuotePowerShellString(outputFile)}} -Append -Encoding UTF8
    exit 1
}
""";
            File.WriteAllText(scriptFile, wrappedScript, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            using var process = new Process();
            process.StartInfo = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -File {QuoteArgument(scriptFile)}"
            };

            try
            {
                if (!process.Start())
                {
                    return new SetupcResult(-1, ReadCommandOutput(outputFile), "Не удалось запустить PowerShell с правами администратора.");
                }
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
            {
                return new SetupcResult(ErrorCancelled, ReadCommandOutput(outputFile), "Запрос прав администратора был отменен.");
            }
            catch (Win32Exception ex)
            {
                return new SetupcResult(ex.NativeErrorCode, ReadCommandOutput(outputFile), ex.Message);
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

                return new SetupcResult(-1, ReadCommandOutput(outputFile), "Время ожидания PowerShell с правами администратора истекло.");
            }

            return new SetupcResult(process.ExitCode, ReadCommandOutput(outputFile), string.Empty);
        }
        finally
        {
            DeleteTempFile(scriptFile);
            DeleteTempFile(outputFile);
        }
    }

    private static SetupcResult RunElevatedCmdInCom0com(string command)
    {
        var setupcPath = FindSetupcPath();
        if (setupcPath is null)
        {
            return new SetupcResult(
                -1,
                string.Empty,
                "setupc.exe не найден. Приложение проверило реестр установки com0com, COM0COM_HOME, PATH и стандартные каталоги Program Files.");
        }

        var com0comDirectory = Path.GetDirectoryName(setupcPath);
        if (string.IsNullOrWhiteSpace(com0comDirectory))
        {
            return new SetupcResult(-1, string.Empty, $"Не удалось определить каталог com0com для {setupcPath}.");
        }

        var scriptFile = Path.Combine(Path.GetTempPath(), $"DeviceEmulator_com0com_{Guid.NewGuid():N}.cmd");
        var outputFile = Path.Combine(Path.GetTempPath(), $"DeviceEmulator_com0com_{Guid.NewGuid():N}.txt");

        try
        {
            var script = $$"""
@echo off
chcp 65001 > nul
(
cd /d "{{com0comDirectory}}"
{{command}}
) > "{{outputFile}}" 2>&1
exit /b %ERRORLEVEL%
""";
            File.WriteAllText(scriptFile, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            using var process = new Process();
            process.StartInfo = new ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                Arguments = $"/d /c {QuoteArgument(scriptFile)}"
            };

            try
            {
                if (!process.Start())
                {
                    return new SetupcResult(-1, ReadCommandOutput(outputFile), "Не удалось запустить CMD с правами администратора.");
                }
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
            {
                return new SetupcResult(ErrorCancelled, ReadCommandOutput(outputFile), "Запрос прав администратора был отменен.");
            }
            catch (Win32Exception ex)
            {
                return new SetupcResult(ex.NativeErrorCode, ReadCommandOutput(outputFile), ex.Message);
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

                return new SetupcResult(-1, ReadCommandOutput(outputFile), "Время ожидания CMD с правами администратора истекло.");
            }

            return new SetupcResult(process.ExitCode, ReadCommandOutput(outputFile), string.Empty);
        }
        finally
        {
            DeleteTempFile(scriptFile);
            DeleteTempFile(outputFile);
        }
    }

    private static void LogCommandResult(
        SessionLogger logger,
        DeviceConfig config,
        string prefix,
        SetupcResult result)
    {
        var category = result.ExitCode == 0
            ? LogCategory.ConnectionInfo
            : LogCategory.ConnectionError;
        var status = result.ExitCode == 0 ? "выполнено" : "ошибка";

        logger.Log(
            category,
            $"{prefix}: {status}. {FormatCommandOutput(result)}",
            config.Id,
            config.Name);
    }

    private static string FormatCommandOutput(SetupcResult result)
    {
        return FormatSetupOutput(result);
    }

    private static string ReadCommandOutput(string outputFile)
    {
        try
        {
            return File.Exists(outputFile)
                ? File.ReadAllText(outputFile, Encoding.UTF8)
                : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static void DeleteTempFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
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

    private static string QuoteArgument(string argument)
    {
        if (!argument.Any(char.IsWhiteSpace) && !argument.Contains('"'))
        {
            return argument;
        }

        return "\"" + argument.Replace("\"", "\\\"") + "\"";
    }

    private static string QuotePowerShellString(string value)
    {
        return "'" + value.Replace("'", "''") + "'";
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

    private sealed record UnavailableComPort(string PortName, string Reason);
}
