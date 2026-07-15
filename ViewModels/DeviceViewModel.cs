using System.ComponentModel;
using System.Runtime.CompilerServices;
using DeviceEmulator.Models;

namespace DeviceEmulator.ViewModels;

public sealed class DeviceViewModel : INotifyPropertyChanged
{
    private DeviceConfig _config;
    private ConnectionStatus _status = ConnectionStatus.Stopped;

    public DeviceViewModel(DeviceConfig config)
    {
        _config = config.Clone();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public Guid Id => _config.Id;

    public string Name => _config.Name;

    public DeviceConnectionType Type => _config.Type;

    public string TypeText => GetTypeDisplayName(_config.Type);

    public string RequestEndpoint => _config.RequestEndpoint;

    public string RequestEndpointDisplay
    {
        get
        {
            if (_config.Type == DeviceConnectionType.Com
                && _config.CreateVirtualSerialPair
                && !string.IsNullOrWhiteSpace(_config.VirtualSerialPeerEndpoint))
            {
                return $"{_config.RequestEndpoint} <-> {_config.VirtualSerialPeerEndpoint}";
            }

            return _config.RequestEndpoint;
        }
    }

    public bool UseSeparateResponseEndpoint => _config.UseSeparateResponseEndpoint;

    public string ResponseEndpoint => _config.ResponseEndpoint;

    public bool CreateVirtualSerialPair => _config.CreateVirtualSerialPair;

    public string VirtualSerialPeerEndpoint => _config.VirtualSerialPeerEndpoint;

    public IReadOnlyList<ResponseTableEntry> ResponseTable => _config.ResponseTable;

    public string ResponseText => _config.ResponseText;

    public string SerialSettingsDisplay => _config.Type switch
    {
        DeviceConnectionType.Com =>
            $"{_config.SerialDataBits}/{GetParityDisplayName(_config.SerialParity)}/{GetStopBitsDisplayName(_config.SerialStopBits)}",
        DeviceConnectionType.Usb => "USB/IP OUT 01 / IN 81",
        _ => string.Empty
    };

    public string ResponseMode => _config.UseSeparateResponseEndpoint ? "Отдельный порт" : "Тот же порт";

    public string ResponseEndpointDisplay => _config.UseSeparateResponseEndpoint ? _config.ResponseEndpoint : "Источник запроса";

    public ConnectionStatus Status
    {
        get => _status;
        set
        {
            if (_status == value)
            {
                return;
            }

            _status = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusText));
        }
    }

    public string StatusText => _status switch
    {
        ConnectionStatus.Stopped => "Отключено",
        ConnectionStatus.Running => "Включено",
        ConnectionStatus.Faulted => "Ошибка",
        _ => _status.ToString()
    };

    public DeviceConfig ToConfig()
    {
        return _config.Clone();
    }

    public void Update(DeviceConfig config)
    {
        _config = config.Clone();

        OnPropertyChanged(nameof(Id));
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Type));
        OnPropertyChanged(nameof(TypeText));
        OnPropertyChanged(nameof(RequestEndpoint));
        OnPropertyChanged(nameof(RequestEndpointDisplay));
        OnPropertyChanged(nameof(UseSeparateResponseEndpoint));
        OnPropertyChanged(nameof(ResponseEndpoint));
        OnPropertyChanged(nameof(CreateVirtualSerialPair));
        OnPropertyChanged(nameof(VirtualSerialPeerEndpoint));
        OnPropertyChanged(nameof(ResponseTable));
        OnPropertyChanged(nameof(ResponseText));
        OnPropertyChanged(nameof(SerialSettingsDisplay));
        OnPropertyChanged(nameof(ResponseMode));
        OnPropertyChanged(nameof(ResponseEndpointDisplay));
    }

    public void UpdateResponseTable(IEnumerable<ResponseTableEntry> responseTable)
    {
        _config.UpdateResponseTable(responseTable);
        OnPropertyChanged(nameof(ResponseTable));
        OnPropertyChanged(nameof(ResponseText));
    }

    public static string GetTypeDisplayName(DeviceConnectionType type)
    {
        return type switch
        {
            DeviceConnectionType.Tcp => "TCP",
            DeviceConnectionType.Udp => "UDP",
            DeviceConnectionType.Com => "COM",
            DeviceConnectionType.Usb => "USB",
            _ => type.ToString()
        };
    }

    private static string GetParityDisplayName(System.IO.Ports.Parity parity)
    {
        return parity switch
        {
            System.IO.Ports.Parity.None => "Нет",
            System.IO.Ports.Parity.Even => "Чёт",
            System.IO.Ports.Parity.Odd => "Нечёт",
            System.IO.Ports.Parity.Mark => "Маркер",
            System.IO.Ports.Parity.Space => "Пробел",
            _ => parity.ToString()
        };
    }

    private static string GetStopBitsDisplayName(System.IO.Ports.StopBits stopBits)
    {
        return stopBits switch
        {
            System.IO.Ports.StopBits.One => "1",
            System.IO.Ports.StopBits.OnePointFive => "1.5",
            System.IO.Ports.StopBits.Two => "2",
            _ => stopBits.ToString()
        };
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
