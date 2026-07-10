using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace DeviceEmulator.Models;

public sealed class ResponseTableEntry : INotifyPropertyChanged
{
    private string _requestText = string.Empty;
    private string _responseText = string.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string RequestText
    {
        get => _requestText;
        set
        {
            if (_requestText == value)
            {
                return;
            }

            _requestText = value ?? string.Empty;
            OnPropertyChanged();
        }
    }

    public string ResponseText
    {
        get => _responseText;
        set
        {
            if (_responseText == value)
            {
                return;
            }

            _responseText = value ?? string.Empty;
            OnPropertyChanged();
        }
    }

    public ResponseTableEntry Clone()
    {
        return new ResponseTableEntry
        {
            RequestText = RequestText ?? string.Empty,
            ResponseText = ResponseText ?? string.Empty
        };
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
