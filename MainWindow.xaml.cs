using System.Collections.Specialized;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO.Ports;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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
    private readonly HashSet<ResponseTableEntry> _trackedResponseTableRows = [];
    private bool _isClosing;
    private bool _isLoadingResponseTable;

    public MainWindow()
    {
        InitializeComponent();

        Devices = [];
        DeviceFilters = [];
        VisibleLogs = [];
        ResponseTableRows = [];
        ConnectionTypes =
        [
            new EnumOption<DeviceConnectionType>("TCP", DeviceConnectionType.Tcp),
            new EnumOption<DeviceConnectionType>("UDP", DeviceConnectionType.Udp),
            new EnumOption<DeviceConnectionType>("COM", DeviceConnectionType.Com),
            new EnumOption<DeviceConnectionType>("USB", DeviceConnectionType.Usb)
        ];
        SerialDataBitsOptions =
        [
            new EnumOption<int>("5", 5),
            new EnumOption<int>("6", 6),
            new EnumOption<int>("7", 7),
            new EnumOption<int>("8", 8)
        ];
        SerialParityOptions =
        [
            new EnumOption<Parity>("Нет", Parity.None),
            new EnumOption<Parity>("Чётная", Parity.Even),
            new EnumOption<Parity>("Нечётная", Parity.Odd),
            new EnumOption<Parity>("Маркер", Parity.Mark),
            new EnumOption<Parity>("Пробел", Parity.Space)
        ];
        SerialStopBitsOptions =
        [
            new EnumOption<StopBits>("1", StopBits.One),
            new EnumOption<StopBits>("1.5", StopBits.OnePointFive),
            new EnumOption<StopBits>("2", StopBits.Two)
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
        ResponseTableRows.CollectionChanged += ResponseTableRows_CollectionChanged;
        TypeComboBox.ItemsSource = ConnectionTypes;
        TypeComboBox.SelectedValue = DeviceConnectionType.Tcp;
        SerialDataBitsComboBox.ItemsSource = SerialDataBitsOptions;
        SerialDataBitsComboBox.SelectedValue = 8;
        SerialParityComboBox.ItemsSource = SerialParityOptions;
        SerialParityComboBox.SelectedValue = Parity.None;
        SerialStopBitsComboBox.ItemsSource = SerialStopBitsOptions;
        SerialStopBitsComboBox.SelectedValue = StopBits.One;
        LogCategoryComboBox.ItemsSource = LogFilters;
        LogCategoryComboBox.SelectedIndex = 0;

        _logger.EntryLogged += Logger_EntryLogged;

        ResetEndpointFields();
        LoadDevices();
        UpdateConnectionPanels();
        UpdateResponseTableSaveButtonState();
        UpdateStatusText();

        _logger.Log(LogCategory.ProgramInfo, "Программа запущена.");
    }

    public ObservableCollection<DeviceViewModel> Devices { get; }

    public ObservableCollection<SelectableDeviceFilter> DeviceFilters { get; }

    public ObservableCollection<LogEntryViewModel> VisibleLogs { get; }

    public ObservableCollection<ResponseTableEntry> ResponseTableRows { get; }

    public IReadOnlyList<EnumOption<DeviceConnectionType>> ConnectionTypes { get; }

    public IReadOnlyList<EnumOption<int>> SerialDataBitsOptions { get; }

    public IReadOnlyList<EnumOption<Parity>> SerialParityOptions { get; }

    public IReadOnlyList<EnumOption<StopBits>> SerialStopBitsOptions { get; }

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
        if (!DeleteDevicePorts(device))
        {
            MessageBox.Show(
                this,
                "Не удалось удалить COM-порты из системы. Строка оставлена в таблице.",
                "Ошибка удаления",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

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
        var selectedDevice = SelectedDevice;

        try
        {
            config = BuildConfigFromForm(selectedDevice?.Id ?? Guid.NewGuid());
            if (selectedDevice is null)
            {
                NetworkEndpointPreflight.EnsureCanOpenEndpoints(
                    config.Type,
                    config.RequestEndpoint,
                    config.UseSeparateResponseEndpoint,
                    config.ResponseEndpoint);
            }

            PrepareConfigForSave(config, selectedDevice);
        }
        catch (Exception ex)
        {
            _logger.Log(LogCategory.ProgramError, $"Ошибка в настройках соединения: {ex.Message}");
            MessageBox.Show(this, ex.Message, "Ошибка в настройках", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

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
        UpdateResponseTableSaveButtonState();
    }

    private void SaveResponseTable_Click(object sender, RoutedEventArgs e)
    {
        var selectedDevice = SelectedDevice;
        if (selectedDevice is null)
        {
            MessageBox.Show(
                this,
                "Выберите соединение, для которого нужно сохранить таблицу ответов.",
                "Соединение не выбрано",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        if (!HasUnsavedResponseTableChanges())
        {
            UpdateResponseTableSaveButtonState();
            return;
        }

        List<ResponseTableEntry> responseTable;
        try
        {
            responseTable = BuildResponseTable();
        }
        catch (Exception ex)
        {
            _logger.Log(LogCategory.ProgramError, $"Ошибка в таблице ответов: {ex.Message}");
            MessageBox.Show(this, ex.Message, "Ошибка в таблице ответов", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        selectedDevice.UpdateResponseTable(responseTable);
        if (_activeConnections.TryGetValue(selectedDevice.Id, out var connection))
        {
            connection.UpdateResponseTable(responseTable);
        }

        SaveDevices();
        UpdateResponseTableSaveButtonState();
        _logger.Log(LogCategory.ProgramInfo, $"Таблица ответов соединения \"{selectedDevice.Name}\" сохранена.");
    }

    private void DevicesGrid_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (SelectedDevice is null)
        {
            SaveDeviceButton.Content = "Добавить";
            UpdateResponseTableSaveButtonState();
            return;
        }

        LoadForm(SelectedDevice);
        SaveDeviceButton.Content = "Сохранить";
    }

    private void TypeComboBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        UpdateConnectionPanels();
    }

    private void UseSeparateNetworkPortsCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        UpdateNetworkResponsePortState();
    }

    private void LogCategoryComboBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        RefreshVisibleLogs();
    }

    private void EndpointTextBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox textBox)
        {
            textBox.SelectAll();
        }
    }

    private void EndpointTextBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not TextBox textBox || textBox.IsKeyboardFocusWithin)
        {
            return;
        }

        e.Handled = true;
        textBox.Focus();
    }

    private void ClearLogs_Click(object sender, RoutedEventArgs e)
    {
        _screenLogEntries.Clear();
        VisibleLogs.Clear();
    }

    private void AddResponseTableRow_Click(object sender, RoutedEventArgs e)
    {
        var row = new ResponseTableEntry();
        ResponseTableRows.Add(row);
        ResponseTableGrid.SelectedItem = row;
        ResponseTableGrid.ScrollIntoView(row);
        ResponseTableGrid.CurrentCell = new DataGridCellInfo(row, ResponseTableGrid.Columns[0]);
        ResponseTableGrid.BeginEdit();
    }

    private void RemoveResponseTableRow_Click(object sender, RoutedEventArgs e)
    {
        ResponseTableGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        ResponseTableGrid.CommitEdit(DataGridEditingUnit.Row, true);

        if (ResponseTableGrid.SelectedItem is ResponseTableEntry row)
        {
            ResponseTableRows.Remove(row);
        }
    }

    private void ResponseTableGrid_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        if (e.EditAction != DataGridEditAction.Commit || e.Column.DisplayIndex != 0)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(
            new Action(() => RemoveDuplicateResponseRequests(showMessage: true)),
            DispatcherPriority.Background);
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
            var config = device.ToConfig();
            VirtualSerialPairManager.EnablePortsIfRequested(config, _logger);

            var connection = DeviceConnectionFactory.Create(config, _logger);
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

            VirtualSerialPairManager.DisablePortsIfRequested(device.ToConfig(), _logger);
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
            VirtualSerialPairManager.DisablePortsIfRequested(device.ToConfig(), _logger);
            device.Status = ConnectionStatus.Stopped;
            _logger.Log(LogCategory.ProgramInfo, $"Соединение \"{device.Name}\" отключено.");
        }
    }

    private async Task RestartDeviceAsync(DeviceViewModel device)
    {
        await StopDeviceAsync(device);
        VirtualSerialPairManager.RestartPortsIfRequested(device.ToConfig(), _logger);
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

        var createVirtualSerialPair = type == DeviceConnectionType.Com;
        var requestEndpoint = BuildRequestEndpoint(type);
        var useSeparateResponse = IsNetworkType(type) && UseSeparateNetworkPortsCheckBox.IsChecked == true;
        var responseEndpoint = useSeparateResponse
            ? BuildNetworkResponseEndpoint()
            : string.Empty;
        var virtualSerialPeerEndpoint = createVirtualSerialPair
            ? BuildVirtualSerialPeerEndpoint()
            : string.Empty;
        var serialDataBits = GetSelectedSerialDataBits();
        var serialParity = GetSelectedSerialParity();
        var serialStopBits = GetSelectedSerialStopBits();
        var usbVendorId = type == DeviceConnectionType.Usb
            ? UsbDeviceIdentity.Parse(UsbVendorIdTextBox.Text, "USB VID")
            : DeviceConfig.DefaultUsbVendorId;
        var usbProductId = type == DeviceConnectionType.Usb
            ? UsbDeviceIdentity.Parse(UsbProductIdTextBox.Text, "USB PID")
            : DeviceConfig.DefaultUsbProductId;
        var responseTable = BuildResponseTable();

        ValidateEndpoint(
            type,
            requestEndpoint,
            responseEndpoint,
            useSeparateResponse,
            createVirtualSerialPair,
            virtualSerialPeerEndpoint,
            serialDataBits,
            serialStopBits,
            usbVendorId,
            usbProductId);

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
            SerialDataBits = serialDataBits,
            SerialParity = serialParity,
            SerialStopBits = serialStopBits,
            UsbVendorId = usbVendorId,
            UsbProductId = usbProductId,
            ResponseTable = responseTable,
            ResponseText = responseTable.FirstOrDefault(row => string.IsNullOrEmpty(row.RequestText))?.ResponseText ?? string.Empty
        };
    }

    private List<ResponseTableEntry> BuildResponseTable()
    {
        ResponseTableGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        ResponseTableGrid.CommitEdit(DataGridEditingUnit.Row, true);
        RemoveDuplicateResponseRequests(showMessage: false);

        var responseTable = CreateResponseTableSnapshot();

        var duplicateRequest = responseTable
            .GroupBy(row => row.RequestText, StringComparer.Ordinal)
            .FirstOrDefault(group => group.Count() > 1);

        if (duplicateRequest is not null)
        {
            var requestDisplay = string.IsNullOrEmpty(duplicateRequest.Key)
                ? "пустой запрос"
                : duplicateRequest.Key;
            throw new InvalidOperationException($"В таблице ответов запрос \"{requestDisplay}\" указан несколько раз.");
        }

        return responseTable;
    }

    private List<ResponseTableEntry> CreateResponseTableSnapshot()
    {
        return ResponseTableRows
            .Select(row => new ResponseTableEntry
            {
                RequestText = row.RequestText ?? string.Empty,
                ResponseText = row.ResponseText ?? string.Empty
            })
            .Where(row => !string.IsNullOrWhiteSpace(row.RequestText) || !string.IsNullOrWhiteSpace(row.ResponseText))
            .ToList();
    }

    private bool HasUnsavedResponseTableChanges()
    {
        if (SelectedDevice is null)
        {
            return false;
        }

        var currentTable = CreateResponseTableSnapshot();
        var savedTable = SelectedDevice.ResponseTable;
        if (currentTable.Count != savedTable.Count)
        {
            return true;
        }

        for (var i = 0; i < currentTable.Count; i++)
        {
            if (!string.Equals(currentTable[i].RequestText, savedTable[i].RequestText ?? string.Empty, StringComparison.Ordinal)
                || !string.Equals(currentTable[i].ResponseText, savedTable[i].ResponseText ?? string.Empty, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private void UpdateResponseTableSaveButtonState()
    {
        SaveResponseTableButton.IsEnabled = HasUnsavedResponseTableChanges();
    }

    private void ResponseTableRows_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (var row in _trackedResponseTableRows.ToList())
            {
                UntrackResponseTableRow(row);
            }

            foreach (var row in ResponseTableRows)
            {
                TrackResponseTableRow(row);
            }
        }
        else
        {
            if (e.OldItems is not null)
            {
                foreach (var row in e.OldItems.OfType<ResponseTableEntry>())
                {
                    UntrackResponseTableRow(row);
                }
            }

            if (e.NewItems is not null)
            {
                foreach (var row in e.NewItems.OfType<ResponseTableEntry>())
                {
                    TrackResponseTableRow(row);
                }
            }
        }

        if (!_isLoadingResponseTable)
        {
            UpdateResponseTableSaveButtonState();
        }
    }

    private void TrackResponseTableRow(ResponseTableEntry row)
    {
        if (_trackedResponseTableRows.Add(row))
        {
            row.PropertyChanged += ResponseTableRow_PropertyChanged;
        }
    }

    private void UntrackResponseTableRow(ResponseTableEntry row)
    {
        if (_trackedResponseTableRows.Remove(row))
        {
            row.PropertyChanged -= ResponseTableRow_PropertyChanged;
        }
    }

    private void ResponseTableRow_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isLoadingResponseTable
            || e.PropertyName is not (nameof(ResponseTableEntry.RequestText) or nameof(ResponseTableEntry.ResponseText)))
        {
            return;
        }

        UpdateResponseTableSaveButtonState();
    }

    private void RemoveDuplicateResponseRequests(bool showMessage)
    {
        var duplicateGroups = ResponseTableRows
            .Where(row => !string.IsNullOrEmpty(row.RequestText))
            .GroupBy(row => row.RequestText, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .ToList();

        if (duplicateGroups.Count == 0)
        {
            return;
        }

        foreach (var group in duplicateGroups)
        {
            foreach (var duplicateRow in group.Skip(1))
            {
                duplicateRow.RequestText = string.Empty;
            }
        }

        if (showMessage)
        {
            MessageBox.Show(
                this,
                "В таблице уже есть строка с таким запросом. Повторный запрос очищен.",
                "Дубликат запроса",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private bool DeleteDevicePorts(DeviceViewModel device)
    {
        return VirtualSerialPairManager.RemovePairIfRequested(device.ToConfig(), _logger);
    }

    private void PrepareConfigForSave(DeviceConfig config, DeviceViewModel? selectedDevice)
    {
        if (config.Type != DeviceConnectionType.Com || !config.CreateVirtualSerialPair)
        {
            return;
        }

        if (selectedDevice is not null && SameVirtualSerialPair(config, selectedDevice.ToConfig()))
        {
            var oldConfig = selectedDevice.ToConfig();
            config.VirtualSerialRequestCncName = oldConfig.VirtualSerialRequestCncName;
            config.VirtualSerialPeerCncName = oldConfig.VirtualSerialPeerCncName;
            return;
        }

        if (selectedDevice is not null)
        {
            if (!VirtualSerialPairManager.RemovePairIfRequested(selectedDevice.ToConfig(), _logger))
            {
                throw new InvalidOperationException("Не удалось удалить старую виртуальную COM-пару. Новая пара не создана.");
            }
        }

        VirtualSerialPairManager.CreatePairForConfig(config, _logger);
    }

    private static bool SameVirtualSerialPair(DeviceConfig left, DeviceConfig right)
    {
        return left.Type == DeviceConnectionType.Com
            && right.Type == DeviceConnectionType.Com
            && left.CreateVirtualSerialPair
            && right.CreateVirtualSerialPair
            && string.Equals(left.RequestEndpoint, right.RequestEndpoint, StringComparison.OrdinalIgnoreCase)
            && string.Equals(left.VirtualSerialPeerEndpoint, right.VirtualSerialPeerEndpoint, StringComparison.OrdinalIgnoreCase);
    }

    private static void ValidateEndpoint(
        DeviceConnectionType type,
        string requestEndpoint,
        string responseEndpoint,
        bool useSeparateResponse,
        bool createVirtualSerialPair,
        string virtualSerialPeerEndpoint,
        int serialDataBits,
        StopBits serialStopBits,
        ushort usbVendorId,
        ushort usbProductId)
    {
        switch (type)
        {
            case DeviceConnectionType.Tcp:
            case DeviceConnectionType.Udp:
            {
                var requestNetworkEndpoint = EndpointParser.ParseLocalNetworkEndpoint(requestEndpoint);
                if (useSeparateResponse)
                {
                    var responseNetworkEndpoint = EndpointParser.ParseLocalNetworkEndpoint(responseEndpoint);
                    if (requestNetworkEndpoint.Port == responseNetworkEndpoint.Port)
                    {
                        throw new InvalidOperationException("Для TCP/UDP укажите разные порты входа и выхода.");
                    }
                }

                break;
            }
            case DeviceConnectionType.Com:
                var requestSerialEndpoint = EndpointParser.ParseSerialEndpoint(requestEndpoint);
                ValidateSerialSettings(serialDataBits, serialStopBits);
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
            case DeviceConnectionType.Usb:
                if (usbVendorId == 0 || usbProductId == 0)
                {
                    throw new InvalidOperationException("USB VID и PID должны быть в диапазоне 0001-FFFF.");
                }

                break;
            default:
                throw new NotSupportedException($"Тип соединения {type} не поддерживается.");
        }
    }

    private static void ValidateSerialSettings(int dataBits, StopBits stopBits)
    {
        if (dataBits is < 5 or > 8)
        {
            throw new InvalidOperationException("Биты данных должны быть в диапазоне 5-8.");
        }

        if (stopBits == StopBits.None || !Enum.IsDefined(stopBits))
        {
            throw new InvalidOperationException("Выберите количество стоповых битов: 1, 1.5 или 2.");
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
            DeviceConnectionType.Com => BuildSerialEndpoint(
                SerialRequestPortTextBox,
                SerialBaudRateTextBox,
                "запроса"),
            DeviceConnectionType.Usb => UsbDeviceIdentity.Format(
                UsbDeviceIdentity.Parse(UsbVendorIdTextBox.Text, "USB VID"),
                UsbDeviceIdentity.Parse(UsbProductIdTextBox.Text, "USB PID")),
            _ => throw new NotSupportedException($"Тип соединения {type} не поддерживается.")
        };
    }

    private string BuildNetworkResponseEndpoint()
    {
        return BuildNetworkEndpoint(
            RequestIp1TextBox,
            RequestIp2TextBox,
            RequestIp3TextBox,
            RequestIp4TextBox,
            ResponseNetworkPortTextBox,
            "ответа");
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
            throw new InvalidOperationException($"Укажите номер COM-порта {endpointRole}.");
        }

        var baudRateText = baudRateTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(baudRateText))
        {
            baudRateText = "9600";
        }

        if (!int.TryParse(baudRateText, NumberStyles.None, CultureInfo.InvariantCulture, out var baudRate)
            || baudRate <= 0)
        {
            throw new InvalidOperationException($"Скорость COM-порта {endpointRole} должна быть положительным числом.");
        }

        var endpoint = $"COM{portNumber}:{baudRate}";
        EndpointParser.ParseSerialEndpoint(endpoint);
        return endpoint;
    }

    private int GetSelectedSerialDataBits()
    {
        return SerialDataBitsComboBox.SelectedValue is int dataBits ? dataBits : 8;
    }

    private Parity GetSelectedSerialParity()
    {
        return SerialParityComboBox.SelectedValue is Parity parity ? parity : Parity.None;
    }

    private StopBits GetSelectedSerialStopBits()
    {
        return SerialStopBitsComboBox.SelectedValue is StopBits stopBits ? stopBits : StopBits.One;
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
            throw new InvalidOperationException($"COM-порт {endpointRole} должен быть положительным числом, например 7.");
        }

        return portNumber.ToString(CultureInfo.InvariantCulture);
    }

    private void UpdateConnectionPanels()
    {
        var type = GetSelectedConnectionType();
        var isNetwork = IsNetworkType(type);
        var isSerial = IsSerialType(type);
        var isUsb = type == DeviceConnectionType.Usb;

        NetworkRequestPanel.Visibility = isNetwork ? Visibility.Visible : Visibility.Collapsed;
        SerialRequestPanel.Visibility = isSerial ? Visibility.Visible : Visibility.Collapsed;
        UsbRequestPanel.Visibility = isUsb ? Visibility.Visible : Visibility.Collapsed;

        UseSeparateNetworkPortsCheckBox.IsEnabled = isNetwork;
        UpdateNetworkResponsePortState();
        UpdateSerialPanelState();
    }

    private void UpdateNetworkResponsePortState()
    {
        ResponseNetworkPortTextBox.IsEnabled =
            IsNetworkType(GetSelectedConnectionType()) && UseSeparateNetworkPortsCheckBox.IsChecked == true;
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
        ResetNetworkResponseEndpointFields();

        SerialRequestPortTextBox.Clear();
        SerialBaudRateTextBox.Text = "9600";
        VirtualSerialPeerPortTextBox.Clear();
        SerialDataBitsComboBox.SelectedValue = 8;
        SerialParityComboBox.SelectedValue = Parity.None;
        SerialStopBitsComboBox.SelectedValue = StopBits.One;
        UsbVendorIdTextBox.Text = DeviceConfig.DefaultUsbVendorId.ToString("X4", CultureInfo.InvariantCulture);
        UsbProductIdTextBox.Text = DeviceConfig.DefaultUsbProductId.ToString("X4", CultureInfo.InvariantCulture);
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

            if (config.UseSeparateResponseEndpoint)
            {
                UseSeparateNetworkPortsCheckBox.IsChecked = true;
                LoadNetworkResponsePortField(config.ResponseEndpoint);
            }
            else
            {
                ResetNetworkResponseEndpointFields();
            }

            return;
        }

        if (IsSerialType(config.Type))
        {
            LoadSerialEndpointFields(config.RequestEndpoint, SerialRequestPortTextBox, SerialBaudRateTextBox);
            return;
        }

        if (config.Type == DeviceConnectionType.Usb)
        {
            UsbVendorIdTextBox.Text = config.UsbVendorId.ToString("X4", CultureInfo.InvariantCulture);
            UsbProductIdTextBox.Text = config.UsbProductId.ToString("X4", CultureInfo.InvariantCulture);
        }
    }

    private void ResetNetworkResponseEndpointFields()
    {
        UseSeparateNetworkPortsCheckBox.IsChecked = false;
        ResponseNetworkPortTextBox.Clear();
        UpdateNetworkResponsePortState();
    }

    private void LoadNetworkResponsePortField(string endpoint)
    {
        try
        {
            ResponseNetworkPortTextBox.Text = EndpointParser.ParseLocalPort(endpoint).ToString(CultureInfo.InvariantCulture);
        }
        catch
        {
            ResponseNetworkPortTextBox.Clear();
        }

        UpdateNetworkResponsePortState();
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

    private void LoadSerialSettings(DeviceConfig config)
    {
        SerialDataBitsComboBox.SelectedValue = config.SerialDataBits is >= 5 and <= 8
            ? config.SerialDataBits
            : 8;
        SerialParityComboBox.SelectedValue = Enum.IsDefined(config.SerialParity)
            ? config.SerialParity
            : Parity.None;
        SerialStopBitsComboBox.SelectedValue = config.SerialStopBits is StopBits.One or StopBits.OnePointFive or StopBits.Two
            ? config.SerialStopBits
            : StopBits.One;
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
        return type == DeviceConnectionType.Com;
    }

    private void LoadForm(DeviceViewModel device)
    {
        var config = device.ToConfig();

        NameTextBox.Text = device.Name;
        TypeComboBox.SelectedValue = device.Type;
        ResetEndpointFields();
        LoadRequestEndpointFields(config);

        var useVirtualSerialPair = config.Type == DeviceConnectionType.Com;
        if (useVirtualSerialPair)
        {
            LoadVirtualSerialPeerEndpointField(config.VirtualSerialPeerEndpoint);
        }

        LoadSerialSettings(config);

        LoadResponseTable(config);
        UpdateConnectionPanels();
    }

    private void ClearForm()
    {
        NameTextBox.Clear();
        TypeComboBox.SelectedValue = DeviceConnectionType.Tcp;
        ResetEndpointFields();
        ResponseTableRows.Clear();
        UpdateConnectionPanels();
        SaveDeviceButton.Content = "Добавить";
        UpdateResponseTableSaveButtonState();
    }

    private void LoadResponseTable(DeviceConfig config)
    {
        _isLoadingResponseTable = true;
        try
        {
            ResponseTableRows.Clear();

            if (config.ResponseTable.Count == 0 && !string.IsNullOrEmpty(config.ResponseText))
            {
                ResponseTableRows.Add(new ResponseTableEntry
                {
                    ResponseText = config.ResponseText
                });
                return;
            }

            foreach (var entry in config.ResponseTable)
            {
                ResponseTableRows.Add(entry.Clone());
            }

            RemoveDuplicateResponseRequests(showMessage: false);
        }
        finally
        {
            _isLoadingResponseTable = false;
            UpdateResponseTableSaveButtonState();
        }
    }

    private void UpdateSerialPanelState()
    {
        var type = GetSelectedConnectionType();
        var useVirtualSerialPair = type == DeviceConnectionType.Com;
        VirtualSerialPeerPanel.Visibility = useVirtualSerialPair
            ? Visibility.Visible
            : Visibility.Collapsed;
        SerialSettingsPanel.Visibility = IsSerialType(type)
            ? Visibility.Visible
            : Visibility.Collapsed;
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
