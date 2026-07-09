using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DeviceEmulator.Connections;
using DeviceEmulator.Models;
using DeviceEmulator.Services;
using DeviceEmulator.ViewModels;

namespace DeviceEmulator;

public partial class MainWindow : Window
{
    private const int MaxScreenLogEntries = 5000;

    private readonly DeviceConfigStore _configStore = new();
    private readonly Dictionary<Guid, IDeviceConnection> _activeConnections = [];
    private readonly SessionLogger _logger = new();
    private readonly List<LogEntry> _screenLogEntries = [];
    private bool _isClosing;

    public MainWindow()
    {
        InitializeComponent();

        Devices = [];
        DeviceFilters = [];
        VisibleLogs = [];
        ConnectionTypes =
        [
            new EnumOption<DeviceConnectionType>("TCP", DeviceConnectionType.Tcp),
            new EnumOption<DeviceConnectionType>("UDP", DeviceConnectionType.Udp),
            new EnumOption<DeviceConnectionType>("COM", DeviceConnectionType.Com),
            new EnumOption<DeviceConnectionType>("USB", DeviceConnectionType.Usb)
        ];
        LogFilters =
        [
            new LogFilterOption("Все", null),
            new LogFilterOption("Ошибки программы", LogCategory.ProgramError),
            new LogFilterOption("Ошибки соединений", LogCategory.ConnectionError),
            new LogFilterOption("Информация программы", LogCategory.ProgramInfo),
            new LogFilterOption("Информация соединений", LogCategory.ConnectionInfo)
        ];

        DataContext = this;
        TypeComboBox.ItemsSource = ConnectionTypes;
        TypeComboBox.SelectedValue = DeviceConnectionType.Tcp;
        LogCategoryComboBox.ItemsSource = LogFilters;
        LogCategoryComboBox.SelectedIndex = 0;

        _logger.EntryLogged += Logger_EntryLogged;

        ResetEndpointFields();
        LoadDevices();
        UpdateConnectionPanels();
        UpdateStatusText();

        _logger.Log(LogCategory.ProgramInfo, "Программа запущена.");
    }

    public ObservableCollection<DeviceViewModel> Devices { get; }

    public ObservableCollection<SelectableDeviceFilter> DeviceFilters { get; }

    public ObservableCollection<LogEntryViewModel> VisibleLogs { get; }

    public IReadOnlyList<EnumOption<DeviceConnectionType>> ConnectionTypes { get; }

    public IReadOnlyList<LogFilterOption> LogFilters { get; }

    private DeviceViewModel? SelectedDevice => DevicesGrid.SelectedItem as DeviceViewModel;

    private LogCategory? SelectedLogCategory => (LogCategoryComboBox.SelectedItem as LogFilterOption)?.Category;

    private async void StartSelected_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedDevice is null)
        {
            return;
        }

        await StartDeviceAsync(SelectedDevice);
    }

    private async void StopSelected_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedDevice is null)
        {
            return;
        }

        await StopDeviceAsync(SelectedDevice);
    }

    private async void RestartSelected_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedDevice is null)
        {
            return;
        }

        await RestartDeviceAsync(SelectedDevice);
    }

    private async void DeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedDevice is null)
        {
            return;
        }

        var device = SelectedDevice;
        await StopDeviceAsync(device);
        Devices.Remove(device);
        RefreshDeviceFilters();
        SaveDevices();
        ClearForm();

        _logger.Log(LogCategory.ProgramInfo, $"Соединение \"{device.Name}\" удалено.");
    }

    private void NewDevice_Click(object sender, RoutedEventArgs e)
    {
        DevicesGrid.SelectedItem = null;
        ClearForm();
    }

    private async void SaveDevice_Click(object sender, RoutedEventArgs e)
    {
        DeviceConfig config;

        try
        {
            config = BuildConfigFromForm(SelectedDevice?.Id ?? Guid.NewGuid());
        }
        catch (Exception ex)
        {
            _logger.Log(LogCategory.ProgramError, $"Ошибка в настройках соединения: {ex.Message}");
            MessageBox.Show(this, ex.Message, "Ошибка в настройках", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var selectedDevice = SelectedDevice;
        if (selectedDevice is null)
        {
            var device = new DeviceViewModel(config);
            Devices.Add(device);
            DevicesGrid.SelectedItem = device;
            SaveDeviceButton.Content = "Сохранить";
            _logger.Log(LogCategory.ProgramInfo, $"Соединение \"{device.Name}\" добавлено.");
        }
        else
        {
            var restartAfterSave = selectedDevice.Status == ConnectionStatus.Running;
            if (restartAfterSave)
            {
                await StopDeviceAsync(selectedDevice);
            }

            selectedDevice.Update(config);

            if (restartAfterSave)
            {
                await StartDeviceAsync(selectedDevice);
            }

            _logger.Log(LogCategory.ProgramInfo, $"Соединение \"{selectedDevice.Name}\" сохранено.");
        }

        RefreshDeviceFilters();
        SaveDevices();
    }

    private void DevicesGrid_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (SelectedDevice is null)
        {
            SaveDeviceButton.Content = "Добавить";
            return;
        }

        LoadForm(SelectedDevice);
        SaveDeviceButton.Content = "Сохранить";
    }

    private void TypeComboBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        UpdateConnectionPanels();
    }

    private void SeparateResponseCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        UpdateResponseEndpointState();
    }

    private void VirtualSerialPairCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        UpdateResponseEndpointState();
        RefreshEndpointHint();
    }

    private void LogCategoryComboBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        RefreshVisibleLogs();
    }

    private void ClearLogs_Click(object sender, RoutedEventArgs e)
    {
        _screenLogEntries.Clear();
        VisibleLogs.Clear();
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_isClosing)
        {
            return;
        }

        e.Cancel = true;
        _isClosing = true;

        await StopAllConnectionsAsync();
        SaveDevices();

        _logger.Log(LogCategory.ProgramInfo, "Программа завершена.");
        _logger.Dispose();

        _ = Dispatcher.BeginInvoke(new Action(Close), DispatcherPriority.Normal);
    }

    private void LoadDevices()
    {
        try
        {
            foreach (var config in _configStore.Load())
            {
                Devices.Add(new DeviceViewModel(config));
            }

            RefreshDeviceFilters();
            _logger.Log(LogCategory.ProgramInfo, $"Загружено соединений: {Devices.Count}.");
        }
        catch (Exception ex)
        {
            _logger.Log(LogCategory.ProgramError, $"Не удалось загрузить конфигурацию: {ex.Message}");
        }
    }

    private void SaveDevices()
    {
        try
        {
            _configStore.Save(Devices.Select(d => d.ToConfig()));
        }
        catch (Exception ex)
        {
            _logger.Log(LogCategory.ProgramError, $"Не удалось сохранить конфигурацию: {ex.Message}");
        }
    }

    private async Task StartDeviceAsync(DeviceViewModel device)
    {
        if (_activeConnections.ContainsKey(device.Id))
        {
            return;
        }

        try
        {
            var connection = DeviceConnectionFactory.Create(device.ToConfig(), _logger);
            await connection.StartAsync();

            _activeConnections[device.Id] = connection;
            device.Status = ConnectionStatus.Running;
            _logger.Log(LogCategory.ProgramInfo, $"Соединение \"{device.Name}\" включено.");
        }
        catch (Exception ex)
        {
            device.Status = ConnectionStatus.Faulted;
            _logger.Log(
                LogCategory.ConnectionError,
                $"Не удалось включить соединение: {ex.Message}",
                device.Id,
                device.Name);
        }
    }

    private async Task StopDeviceAsync(DeviceViewModel device)
    {
        if (!_activeConnections.TryGetValue(device.Id, out var connection))
        {
            if (device.Status != ConnectionStatus.Stopped)
            {
                device.Status = ConnectionStatus.Stopped;
            }

            return;
        }

        try
        {
            await connection.StopAsync();
            await connection.DisposeAsync();
        }
        catch (Exception ex)
        {
            _logger.Log(
                LogCategory.ConnectionError,
                $"Ошибка при остановке соединения: {ex.Message}",
                device.Id,
                device.Name);
        }
        finally
        {
            _activeConnections.Remove(device.Id);
            device.Status = ConnectionStatus.Stopped;
            _logger.Log(LogCategory.ProgramInfo, $"Соединение \"{device.Name}\" отключено.");
        }
    }

    private async Task RestartDeviceAsync(DeviceViewModel device)
    {
        await StopDeviceAsync(device);
        await StartDeviceAsync(device);
    }

    private async Task StopAllConnectionsAsync()
    {
        foreach (var device in Devices.ToList())
        {
            await StopDeviceAsync(device);
        }
    }

    private DeviceConfig BuildConfigFromForm(Guid id)
    {
        var name = NameTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new InvalidOperationException("Укажите название устройства.");
        }

        if (TypeComboBox.SelectedValue is not DeviceConnectionType type)
        {
            throw new InvalidOperationException("Выберите тип соединения.");
        }

        var createVirtualSerialPair = type == DeviceConnectionType.Com
            && VirtualSerialPairCheckBox.IsChecked == true;
        var requestEndpoint = BuildRequestEndpoint(type);
        var useSeparateResponse = SeparateResponseCheckBox.IsChecked == true && !createVirtualSerialPair;
        var responseEndpoint = useSeparateResponse ? BuildResponseEndpoint(type) : string.Empty;
        var virtualSerialPeerEndpoint = createVirtualSerialPair
            ? BuildVirtualSerialPeerEndpoint()
            : string.Empty;

        ValidateEndpoint(
            type,
            requestEndpoint,
            responseEndpoint,
            useSeparateResponse,
            createVirtualSerialPair,
            virtualSerialPeerEndpoint);

        return new DeviceConfig
        {
            Id = id,
            Name = name,
            Type = type,
            RequestEndpoint = requestEndpoint,
            UseSeparateResponseEndpoint = useSeparateResponse,
            ResponseEndpoint = responseEndpoint,
            CreateVirtualSerialPair = createVirtualSerialPair,
            VirtualSerialPeerEndpoint = virtualSerialPeerEndpoint,
            ResponseText = ResponseTextBox.Text
        };
    }

    private static void ValidateEndpoint(
        DeviceConnectionType type,
        string requestEndpoint,
        string responseEndpoint,
        bool useSeparateResponse,
        bool createVirtualSerialPair,
        string virtualSerialPeerEndpoint)
    {
        switch (type)
        {
            case DeviceConnectionType.Tcp:
            case DeviceConnectionType.Udp:
                EndpointParser.ParseLocalNetworkEndpoint(requestEndpoint);
                if (useSeparateResponse)
                {
                    EndpointParser.ParseNetworkEndpoint(responseEndpoint);
                }

                break;
            case DeviceConnectionType.Com:
            case DeviceConnectionType.Usb:
                var requestSerialEndpoint = EndpointParser.ParseSerialEndpoint(requestEndpoint);
                if (useSeparateResponse)
                {
                    EndpointParser.ParseSerialEndpoint(responseEndpoint);
                }

                if (createVirtualSerialPair)
                {
                    var peerSerialEndpoint = EndpointParser.ParseSerialEndpoint(virtualSerialPeerEndpoint);
                    if (string.Equals(
                            requestSerialEndpoint.PortName,
                            peerSerialEndpoint.PortName,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException("Для виртуальной COM-пары укажите два разных порта.");
                    }
                }

                break;
            default:
                throw new NotSupportedException($"Тип соединения {type} не поддерживается.");
        }
    }

    private string BuildRequestEndpoint(DeviceConnectionType type)
    {
        return type switch
        {
            DeviceConnectionType.Tcp or DeviceConnectionType.Udp => BuildNetworkEndpoint(
                RequestIp1TextBox,
                RequestIp2TextBox,
                RequestIp3TextBox,
                RequestIp4TextBox,
                RequestNetworkPortTextBox,
                "запроса"),
            DeviceConnectionType.Com or DeviceConnectionType.Usb => BuildSerialEndpoint(
                SerialRequestPortTextBox,
                SerialBaudRateTextBox,
                "запроса"),
            _ => throw new NotSupportedException($"Тип соединения {type} не поддерживается.")
        };
    }

    private string BuildResponseEndpoint(DeviceConnectionType type)
    {
        return type switch
        {
            DeviceConnectionType.Tcp or DeviceConnectionType.Udp => BuildNetworkEndpoint(
                ResponseIp1TextBox,
                ResponseIp2TextBox,
                ResponseIp3TextBox,
                ResponseIp4TextBox,
                ResponseNetworkPortTextBox,
                "ответа"),
            DeviceConnectionType.Com or DeviceConnectionType.Usb => BuildSerialEndpoint(
                SerialResponsePortTextBox,
                SerialResponseBaudRateTextBox,
                "ответа"),
            _ => throw new NotSupportedException($"Тип соединения {type} не поддерживается.")
        };
    }

    private string BuildVirtualSerialPeerEndpoint()
    {
        return BuildSerialEndpoint(
            VirtualSerialPeerPortTextBox,
            SerialBaudRateTextBox,
            "клиента виртуальной пары");
    }

    private static string BuildNetworkEndpoint(
        TextBox ip1TextBox,
        TextBox ip2TextBox,
        TextBox ip3TextBox,
        TextBox ip4TextBox,
        TextBox portTextBox,
        string endpointRole)
    {
        var address = string.Join(
            ".",
            ParseIpOctet(ip1TextBox, endpointRole, 1),
            ParseIpOctet(ip2TextBox, endpointRole, 2),
            ParseIpOctet(ip3TextBox, endpointRole, 3),
            ParseIpOctet(ip4TextBox, endpointRole, 4));

        var portText = portTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(portText))
        {
            throw new InvalidOperationException($"Укажите порт {endpointRole}.");
        }

        if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            throw new InvalidOperationException($"Порт {endpointRole} должен быть числом.");
        }

        var endpoint = $"{address}:{portText}";
        EndpointParser.ParseNetworkEndpoint(endpoint);
        return endpoint;
    }

    private static int ParseIpOctet(TextBox textBox, string endpointRole, int index)
    {
        var text = textBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new InvalidOperationException($"Заполните {index}-е поле IP для {endpointRole}.");
        }

        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var octet)
            || octet is < 0 or > 255)
        {
            throw new InvalidOperationException($"IP для {endpointRole}: поле {index} должно быть числом 0-255.");
        }

        return octet;
    }

    private static string BuildSerialEndpoint(TextBox portTextBox, TextBox baudRateTextBox, string endpointRole)
    {
        var portNumber = NormalizeComPortNumber(portTextBox.Text, endpointRole);
        if (string.IsNullOrWhiteSpace(portNumber))
        {
            throw new InvalidOperationException($"Укажите номер COM/USB порта {endpointRole}.");
        }

        var baudRateText = baudRateTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(baudRateText))
        {
            baudRateText = "9600";
        }

        if (!int.TryParse(baudRateText, NumberStyles.None, CultureInfo.InvariantCulture, out var baudRate)
            || baudRate <= 0)
        {
            throw new InvalidOperationException($"Скорость COM/USB порта {endpointRole} должна быть положительным числом.");
        }

        var endpoint = $"COM{portNumber}:{baudRate}";
        EndpointParser.ParseSerialEndpoint(endpoint);
        return endpoint;
    }

    private static string NormalizeComPortNumber(string value, string endpointRole)
    {
        var text = value.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        if (text.StartsWith("COM", StringComparison.OrdinalIgnoreCase))
        {
            text = text[3..].Trim();
        }

        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var portNumber)
            || portNumber <= 0)
        {
            throw new InvalidOperationException($"COM/USB порт {endpointRole} должен быть положительным числом, например 7.");
        }

        return portNumber.ToString(CultureInfo.InvariantCulture);
    }

    private void UpdateConnectionPanels()
    {
        var type = GetSelectedConnectionType();
        var isNetwork = IsNetworkType(type);
        var isSerial = IsSerialType(type);

        NetworkRequestPanel.Visibility = isNetwork ? Visibility.Visible : Visibility.Collapsed;
        SerialRequestPanel.Visibility = isSerial ? Visibility.Visible : Visibility.Collapsed;
        VirtualSerialPairCheckBox.Visibility = type == DeviceConnectionType.Com
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (type != DeviceConnectionType.Com && VirtualSerialPairCheckBox.IsChecked == true)
        {
            VirtualSerialPairCheckBox.IsChecked = false;
        }

        UpdateResponseEndpointState();
        RefreshEndpointHint();
    }

    private void ResetEndpointFields()
    {
        SetNetworkEndpointFields(
            IPAddress.Any,
            string.Empty,
            RequestIp1TextBox,
            RequestIp2TextBox,
            RequestIp3TextBox,
            RequestIp4TextBox,
            RequestNetworkPortTextBox);
        SetNetworkEndpointFields(
            IPAddress.Loopback,
            string.Empty,
            ResponseIp1TextBox,
            ResponseIp2TextBox,
            ResponseIp3TextBox,
            ResponseIp4TextBox,
            ResponseNetworkPortTextBox);

        SerialRequestPortTextBox.Clear();
        SerialBaudRateTextBox.Text = "9600";
        SerialResponsePortTextBox.Clear();
        SerialResponseBaudRateTextBox.Text = "9600";
        VirtualSerialPeerPortTextBox.Clear();
        VirtualSerialPairCheckBox.IsChecked = false;
    }

    private void LoadRequestEndpointFields(DeviceConfig config)
    {
        if (IsNetworkType(config.Type))
        {
            LoadNetworkEndpointFields(
                config.RequestEndpoint,
                "0.0.0.0",
                RequestIp1TextBox,
                RequestIp2TextBox,
                RequestIp3TextBox,
                RequestIp4TextBox,
                RequestNetworkPortTextBox);
            return;
        }

        if (IsSerialType(config.Type))
        {
            LoadSerialEndpointFields(config.RequestEndpoint, SerialRequestPortTextBox, SerialBaudRateTextBox);
        }
    }

    private void LoadResponseEndpointFields(DeviceConfig config)
    {
        if (IsNetworkType(config.Type))
        {
            LoadNetworkEndpointFields(
                config.ResponseEndpoint,
                "127.0.0.1",
                ResponseIp1TextBox,
                ResponseIp2TextBox,
                ResponseIp3TextBox,
                ResponseIp4TextBox,
                ResponseNetworkPortTextBox);
            return;
        }

        if (IsSerialType(config.Type))
        {
            LoadSerialEndpointFields(config.ResponseEndpoint, SerialResponsePortTextBox, SerialResponseBaudRateTextBox);
        }
    }

    private static void LoadNetworkEndpointFields(
        string endpoint,
        string defaultHost,
        TextBox ip1TextBox,
        TextBox ip2TextBox,
        TextBox ip3TextBox,
        TextBox ip4TextBox,
        TextBox portTextBox)
    {
        try
        {
            var parsedEndpoint = EndpointParser.ParseNetworkEndpoint(endpoint, defaultHost);
            var addressBytes = parsedEndpoint.Address.GetAddressBytes();
            if (addressBytes.Length != 4)
            {
                parsedEndpoint = EndpointParser.ParseNetworkEndpoint(parsedEndpoint.Port.ToString(CultureInfo.InvariantCulture), defaultHost);
                addressBytes = parsedEndpoint.Address.GetAddressBytes();
            }

            SetNetworkEndpointFields(
                parsedEndpoint.Address,
                parsedEndpoint.Port.ToString(CultureInfo.InvariantCulture),
                ip1TextBox,
                ip2TextBox,
                ip3TextBox,
                ip4TextBox,
                portTextBox);
        }
        catch
        {
            var fallbackEndpoint = EndpointParser.ParseNetworkEndpoint("0", defaultHost);
            SetNetworkEndpointFields(
                fallbackEndpoint.Address,
                string.Empty,
                ip1TextBox,
                ip2TextBox,
                ip3TextBox,
                ip4TextBox,
                portTextBox);
        }
    }

    private static void SetNetworkEndpointFields(
        IPAddress address,
        string port,
        TextBox ip1TextBox,
        TextBox ip2TextBox,
        TextBox ip3TextBox,
        TextBox ip4TextBox,
        TextBox portTextBox)
    {
        var bytes = address.GetAddressBytes();
        if (bytes.Length != 4)
        {
            bytes = IPAddress.Any.GetAddressBytes();
        }

        ip1TextBox.Text = bytes[0].ToString(CultureInfo.InvariantCulture);
        ip2TextBox.Text = bytes[1].ToString(CultureInfo.InvariantCulture);
        ip3TextBox.Text = bytes[2].ToString(CultureInfo.InvariantCulture);
        ip4TextBox.Text = bytes[3].ToString(CultureInfo.InvariantCulture);
        portTextBox.Text = port;
    }

    private static void LoadSerialEndpointFields(string endpoint, TextBox portTextBox, TextBox baudRateTextBox)
    {
        try
        {
            var serialEndpoint = EndpointParser.ParseSerialEndpoint(endpoint);
            portTextBox.Text = GetComPortNumberForDisplay(serialEndpoint.PortName);
            baudRateTextBox.Text = serialEndpoint.BaudRate.ToString(CultureInfo.InvariantCulture);
        }
        catch
        {
            portTextBox.Text = GetComPortNumberForDisplay(endpoint);
            baudRateTextBox.Text = "9600";
        }
    }

    private void LoadVirtualSerialPeerEndpointField(string endpoint)
    {
        try
        {
            var serialEndpoint = EndpointParser.ParseSerialEndpoint(endpoint);
            VirtualSerialPeerPortTextBox.Text = GetComPortNumberForDisplay(serialEndpoint.PortName);
        }
        catch
        {
            VirtualSerialPeerPortTextBox.Text = GetComPortNumberForDisplay(endpoint);
        }
    }

    private static string GetComPortNumberForDisplay(string portName)
    {
        var text = portName.Trim();
        if (text.StartsWith("COM", StringComparison.OrdinalIgnoreCase))
        {
            return text[3..].Trim();
        }

        return text;
    }

    private DeviceConnectionType GetSelectedConnectionType()
    {
        return TypeComboBox.SelectedValue is DeviceConnectionType type
            ? type
            : DeviceConnectionType.Tcp;
    }

    private static bool IsNetworkType(DeviceConnectionType type)
    {
        return type is DeviceConnectionType.Tcp or DeviceConnectionType.Udp;
    }

    private static bool IsSerialType(DeviceConnectionType type)
    {
        return type is DeviceConnectionType.Com or DeviceConnectionType.Usb;
    }

    private void LoadForm(DeviceViewModel device)
    {
        var config = device.ToConfig();

        NameTextBox.Text = device.Name;
        TypeComboBox.SelectedValue = device.Type;
        ResetEndpointFields();
        LoadRequestEndpointFields(config);

        var useVirtualSerialPair = config.Type == DeviceConnectionType.Com && config.CreateVirtualSerialPair;
        VirtualSerialPairCheckBox.IsChecked = useVirtualSerialPair;
        if (useVirtualSerialPair)
        {
            LoadVirtualSerialPeerEndpointField(config.VirtualSerialPeerEndpoint);
        }

        SeparateResponseCheckBox.IsChecked = device.UseSeparateResponseEndpoint && !useVirtualSerialPair;
        if (SeparateResponseCheckBox.IsChecked == true)
        {
            LoadResponseEndpointFields(config);
        }

        ResponseTextBox.Text = device.ResponseText;
        UpdateConnectionPanels();
    }

    private void ClearForm()
    {
        NameTextBox.Clear();
        TypeComboBox.SelectedValue = DeviceConnectionType.Tcp;
        ResetEndpointFields();
        SeparateResponseCheckBox.IsChecked = false;
        ResponseTextBox.Clear();
        UpdateConnectionPanels();
        SaveDeviceButton.Content = "Добавить";
    }

    private void UpdateResponseEndpointState()
    {
        var type = GetSelectedConnectionType();
        var useVirtualSerialPair = type == DeviceConnectionType.Com && VirtualSerialPairCheckBox.IsChecked == true;
        if (useVirtualSerialPair && SeparateResponseCheckBox.IsChecked == true)
        {
            SeparateResponseCheckBox.IsChecked = false;
            return;
        }

        SeparateResponseCheckBox.IsEnabled = !useVirtualSerialPair;
        var useSeparateResponse = SeparateResponseCheckBox.IsChecked == true && !useVirtualSerialPair;

        NetworkResponsePanel.Visibility = IsNetworkType(type) && useSeparateResponse
            ? Visibility.Visible
            : Visibility.Collapsed;
        SerialResponsePanel.Visibility = IsSerialType(type) && useSeparateResponse
            ? Visibility.Visible
            : Visibility.Collapsed;
        VirtualSerialPeerPanel.Visibility = useVirtualSerialPair
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void RefreshEndpointHint()
    {
        var type = GetSelectedConnectionType();
        if (type == DeviceConnectionType.Com && VirtualSerialPairCheckBox.IsChecked == true)
        {
            EndpointHintTextBlock.Text = "Виртуальная COM-пара требует установленного драйвера com0com. Эмулятор открывает первый порт, клиентская программа подключается ко второму.";
        }
        else if (type is DeviceConnectionType.Com or DeviceConnectionType.Usb)
        {
            EndpointHintTextBlock.Text = "COM/USB: укажите имя порта и скорость. Для USB используется режим USB-serial, когда устройство видно в Windows как последовательный порт.";
        }
        else
        {
            EndpointHintTextBlock.Text = "TCP/UDP: IP 0.0.0.0 слушает все локальные интерфейсы. Для подключения с другого ПК используйте реальный IP этого компьютера.";
        }
    }

    private void RefreshDeviceFilters()
    {
        var knownFilters = DeviceFilters.ToDictionary(f => f.DeviceId);

        foreach (var device in Devices)
        {
            if (knownFilters.TryGetValue(device.Id, out var existingFilter))
            {
                existingFilter.Rename(device.Name);
                continue;
            }

            var filter = new SelectableDeviceFilter(device.Id, device.Name);
            filter.PropertyChanged += DeviceFilter_PropertyChanged;
            DeviceFilters.Add(filter);
        }

        foreach (var filter in DeviceFilters.ToList())
        {
            if (Devices.All(d => d.Id != filter.DeviceId))
            {
                filter.PropertyChanged -= DeviceFilter_PropertyChanged;
                DeviceFilters.Remove(filter);
            }
        }

        RefreshVisibleLogs();
    }

    private void DeviceFilter_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SelectableDeviceFilter.IsSelected))
        {
            RefreshVisibleLogs();
        }
    }

    private void Logger_EntryLogged(object? sender, LogEntry entry)
    {
        Dispatcher.Invoke(() =>
        {
            _screenLogEntries.Add(entry);
            if (_screenLogEntries.Count > MaxScreenLogEntries)
            {
                _screenLogEntries.RemoveAt(0);
            }

            if (PassesCurrentFilter(entry))
            {
                VisibleLogs.Add(new LogEntryViewModel(entry));
                LogsListBox.ScrollIntoView(VisibleLogs[^1]);
            }
        });
    }

    private void RefreshVisibleLogs()
    {
        VisibleLogs.Clear();

        foreach (var entry in _screenLogEntries.Where(PassesCurrentFilter))
        {
            VisibleLogs.Add(new LogEntryViewModel(entry));
        }

        if (VisibleLogs.Count > 0)
        {
            LogsListBox.ScrollIntoView(VisibleLogs[^1]);
        }
    }

    private bool PassesCurrentFilter(LogEntry entry)
    {
        var category = SelectedLogCategory;
        if (category is not null && entry.Category != category)
        {
            return false;
        }

        if (entry.DeviceId is null)
        {
            return true;
        }

        return DeviceFilters.FirstOrDefault(f => f.DeviceId == entry.DeviceId)?.IsSelected == true;
    }

    private void UpdateStatusText()
    {
        StatusTextBlock.Text = $"Файл конфигурации: {AppPaths.ConfigFile} | Логи текущей сессии: {_logger.SessionDirectory}";
    }
}
