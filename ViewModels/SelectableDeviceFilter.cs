using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace DeviceEmulator.ViewModels;

public sealed class SelectableDeviceFilter : INotifyPropertyChanged
{
    private bool _isSelected = true;

    public SelectableDeviceFilter(Guid deviceId, string name)
    {
        DeviceId = deviceId;
        Name = name;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public Guid DeviceId { get; }

    public string Name { get; private set; }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value)
            {
                return;
            }

            _isSelected = value;
            OnPropertyChanged();
        }
    }

    public void Rename(string name)
    {
        if (Name == name)
        {
            return;
        }

        Name = name;
        OnPropertyChanged(nameof(Name));
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
