using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using BluetoothBatteryMonitor.App.Models;

namespace BluetoothBatteryMonitor.App.Services.Bluetooth;

public class BleGattBatteryProvider : IBluetoothBatteryProvider
{
    public string Name => "BLE GATT (0x180F)";
    public bool IsSupported => true;

    public event EventHandler<BluetoothDeviceModel>? DeviceUpdated;

    private readonly ConcurrentDictionary<string, BluetoothLEDevice> _activeDevices = new();
    private readonly ConcurrentDictionary<string, GattCharacteristic> _subscribedCharacteristics = new();

    public async Task<IReadOnlyList<BluetoothDeviceModel>> GetDevicesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            string selector = BluetoothLEDevice.GetDeviceSelectorFromPairingState(true);
            var infos = await DeviceInformation.FindAllAsync(selector).AsTask(cancellationToken);
            var results = await Task.WhenAll(infos.Select(info => ReadDeviceAsync(info, cancellationToken)));
            return results.Where(model => model != null).Select(model => model!).ToList();
        }
        catch { return Array.Empty<BluetoothDeviceModel>(); }
    }

    private async Task<BluetoothDeviceModel?> ReadDeviceAsync(DeviceInformation info, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            var token = timeout.Token;
            using var device = await BluetoothLEDevice.FromIdAsync(info.Id).AsTask(token);
            if (device == null || device.ConnectionStatus != BluetoothConnectionStatus.Connected) return null;
            // RK N80 has been observed returning a fixed 100 via GATT while its
            // Windows battery property changes. Prefer the latter until verified.
            if ((device.Name ?? info.Name ?? "").Contains("RK N80", StringComparison.OrdinalIgnoreCase)) return null;
            var services = await device.GetGattServicesForUuidAsync(GattServiceUuids.Battery, BluetoothCacheMode.Uncached).AsTask(token);
            if (services.Status != GattCommunicationStatus.Success || services.Services.Count == 0) return null;
            try
            {
                foreach (var service in services.Services)
                {
                    var chars = await service.GetCharacteristicsForUuidAsync(GattCharacteristicUuids.BatteryLevel, BluetoothCacheMode.Uncached).AsTask(token);
                    if (chars.Status != GattCommunicationStatus.Success || chars.Characteristics.Count == 0) continue;
                    var characteristic = chars.Characteristics[0];
                    var reading = await characteristic.ReadValueAsync(BluetoothCacheMode.Uncached).AsTask(token);
                    if (reading.Status != GattCommunicationStatus.Success || reading.Value == null) continue;
                    byte[] data = reading.Value.ToArray();
                    if (data.Length == 0 || data[0] > 100) continue;
                    var model = new BluetoothDeviceModel
                    {
                        Id = info.Id, Name = !string.IsNullOrWhiteSpace(device.Name) ? device.Name : info.Name ?? "Unknown device",
                        BatteryLevel = data[0], IsConnected = true, DeviceType = DetectDeviceType(info.Name),
                        BluetoothAddress = device.BluetoothAddress != 0 ? device.BluetoothAddress : BluetoothDeviceModel.ExtractMacAddress(info.Id),
                        ProviderSource = "BLE GATT", LastUpdated = DateTime.Now
                    };
                    if (model.Name.Trim().Equals("MX Master 2S", StringComparison.OrdinalIgnoreCase))
                    {
                        var status = await LogitechHidBatteryProvider.ReadMx2sAsync(model.BluetoothAddress, token);
                        if (status != null)
                        {
                            model.IsCharging = status.IsCharging;
                            model.ChargeReportedAt = DateTime.Now;
                            model.ProviderSource = "BLE GATT / HID++";
                        }
                    }
                    return model;
                }
            }
            finally
            {
                foreach (var service in services.Services) service.Dispose();
            }
        }
        catch { }
        return null;
    }

    public void StartMonitoring()
    {
    }

    public void StopMonitoring()
    {
        foreach (var pair in _subscribedCharacteristics)
        {
            try
            {
                pair.Value.ValueChanged -= OnCharacteristicValueChanged;
            }
            catch { }
        }
        _subscribedCharacteristics.Clear();

        foreach (var pair in _activeDevices)
        {
            try
            {
                pair.Value.Dispose();
            }
            catch { }
        }
        _activeDevices.Clear();
    }

    private async Task SubscribeToBatteryNotificationAsync(string deviceId, GattCharacteristic batteryChar, BluetoothDeviceModel model)
    {
        if (_subscribedCharacteristics.ContainsKey(deviceId)) return;

        try
        {
            if (batteryChar.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Notify) ||
                batteryChar.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Indicate))
            {
                batteryChar.ValueChanged += OnCharacteristicValueChanged;
                var status = await batteryChar.WriteClientCharacteristicConfigurationDescriptorAsync(
                    GattClientCharacteristicConfigurationDescriptorValue.Notify);

                if (status == GattCommunicationStatus.Success)
                {
                    _subscribedCharacteristics[deviceId] = batteryChar;
                }
            }
        }
        catch
        {
            // Subscription may not be supported
        }
    }

    private void OnCharacteristicValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        try
        {
            byte[] data = args.CharacteristicValue.ToArray();
            if (data.Length > 0)
            {
                int level = data[0];
                var device = sender.Service.Device;
                var model = new BluetoothDeviceModel
                {
                    Id = device.DeviceId,
                    Name = !string.IsNullOrWhiteSpace(device.Name) ? device.Name : "BLE Device",
                    BatteryLevel = level,
                    IsConnected = device.ConnectionStatus == BluetoothConnectionStatus.Connected,
                    DeviceType = DetectDeviceType(device.Name),
                    BluetoothAddress = device.BluetoothAddress != 0 ? device.BluetoothAddress : BluetoothDeviceModel.ExtractMacAddress(device.DeviceId),
                    ProviderSource = "BLE GATT (Live)",
                    LastUpdated = DateTime.Now
                };

                DeviceUpdated?.Invoke(this, model);
            }
        }
        catch
        {
            // Event processing error
        }
    }

    private static DeviceType DetectDeviceType(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return DeviceType.Generic;
        string lower = name.ToLowerInvariant();

        if (lower.Contains("airpod") || lower.Contains("earbud") || lower.Contains("tws") || lower.Contains("buds") || lower.Contains("freebuds"))
            return DeviceType.Earbuds;
        if (lower.Contains("headphone") || lower.Contains("headset") || lower.Contains("wh-") || lower.Contains("kulaklık") || lower.Contains("soundcore"))
            return DeviceType.Headphones;
        if (lower.Contains("speaker") || lower.Contains("hoparlör") || lower.Contains("soundbar") || lower.Contains("flip") || lower.Contains("charge"))
            return DeviceType.Speaker;
        if (lower.Contains("mouse") || lower.Contains("fare") || lower.Contains("trackball") || lower.Contains("mx master") || lower.Contains("anywhere"))
            return DeviceType.Mouse;
        if (lower.Contains("keyboard") || lower.Contains("klavye") || lower.Contains("keychron") || lower.Contains("k380"))
            return DeviceType.Keyboard;
        if (lower.Contains("controller") || lower.Contains("xbox") || lower.Contains("dualshock") || lower.Contains("dualsense") || lower.Contains("gamepad") || lower.Contains("joy-con"))
            return DeviceType.Gamepad;
        if (lower.Contains("iphone") || lower.Contains("phone") || lower.Contains("telefon") || lower.Contains("galaxy s") || lower.Contains("pixel") || lower.Contains("xperia") || lower.Contains("xiaomi") || lower.Contains("huawei") || lower.Contains("oneplus"))
            return DeviceType.Phone;
        if (lower.Contains("watch") || lower.Contains("saat") || lower.Contains("band") || lower.Contains("fit"))
            return DeviceType.Watch;
        if (lower.Contains("pen") || lower.Contains("stylus") || lower.Contains("pencil"))
            return DeviceType.Stylus;

        return DeviceType.Generic;
    }

    public void Dispose()
    {
        StopMonitoring();
    }
}
