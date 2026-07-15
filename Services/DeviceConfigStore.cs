using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeviceEmulator.Models;

namespace DeviceEmulator.Services;

public sealed class DeviceConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public IReadOnlyList<DeviceConfig> Load()
    {
        AppPaths.EnsureCreated();

        if (!File.Exists(AppPaths.ConfigFile))
        {
            return Array.Empty<DeviceConfig>();
        }

        var json = File.ReadAllText(AppPaths.ConfigFile);
        var configs = JsonSerializer.Deserialize<List<DeviceConfig>>(json, JsonOptions) ?? [];

        foreach (var config in configs)
        {
            if (config.Id == Guid.Empty)
            {
                config.Id = Guid.NewGuid();
            }

            NormalizeResponseEndpoint(config);
            NormalizeUsbIdentity(config);
            NormalizeResponseTable(config);
        }

        return configs;
    }

    private static void NormalizeResponseEndpoint(DeviceConfig config)
    {
        if (config.Type is DeviceConnectionType.Tcp or DeviceConnectionType.Udp
            && config.UseSeparateResponseEndpoint
            && !string.IsNullOrWhiteSpace(config.ResponseEndpoint))
        {
            return;
        }

        config.UseSeparateResponseEndpoint = false;
        config.ResponseEndpoint = string.Empty;
    }

    private static void NormalizeUsbIdentity(DeviceConfig config)
    {
        if (config.Type != DeviceConnectionType.Usb)
        {
            return;
        }

        if (config.UsbVendorId == 0)
        {
            config.UsbVendorId = DeviceConfig.DefaultUsbVendorId;
        }

        if (config.UsbProductId == 0)
        {
            config.UsbProductId = DeviceConfig.DefaultUsbProductId;
        }

        config.RequestEndpoint = UsbDeviceIdentity.Format(config.UsbVendorId, config.UsbProductId);
        config.CreateVirtualSerialPair = false;
        config.VirtualSerialPeerEndpoint = string.Empty;
    }

    public void Save(IEnumerable<DeviceConfig> configs)
    {
        AppPaths.EnsureCreated();

        var json = JsonSerializer.Serialize(configs, JsonOptions);
        File.WriteAllText(AppPaths.ConfigFile, json);
    }

    private static void NormalizeResponseTable(DeviceConfig config)
    {
        config.ResponseTable ??= [];

        if (config.ResponseTable.Count == 0 && !string.IsNullOrEmpty(config.ResponseText))
        {
            config.ResponseTable.Add(new ResponseTableEntry
            {
                ResponseText = config.ResponseText
            });
        }

        foreach (var entry in config.ResponseTable)
        {
            entry.RequestText ??= string.Empty;
            entry.ResponseText ??= string.Empty;
        }
    }
}
