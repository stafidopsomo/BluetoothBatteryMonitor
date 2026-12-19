using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Windows.Devices.Enumeration;
using BluetoothBatteryMonitor.App.Models;

namespace BluetoothBatteryMonitor.App.Services.Bluetooth;

public record NintendoBatteryInfo(
    int Step,
    bool IsCharging,
    string ModelName);

/// <summary>
/// Provider that parses Bluetooth HID telemetry reports (Report 0x21, 0x30, 0x31)
/// for Nintendo Switch Joy-Con (L), Joy-Con (R), and Pro Controller wireless gamepads.
/// </summary>
public class NintendoSwitchBatteryProvider : IBluetoothBatteryProvider
{
    public string Name => "Nintendo Switch Controller (HID Telemetry)";
    public bool IsSupported => true;

    public event EventHandler<BluetoothDeviceModel>? DeviceUpdated;

    public const string NintendoVendorId = "VID_057E";
    private const string HidInterfaceGuid = "{4D1E55B2-F16F-11CF-88CB-001111000030}";
    private const string PnpBatteryKey = "{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2";

    public const ushort PidJoyConL = 0x2006;
    public const ushort PidJoyConR = 0x2007;
    public const ushort PidProController = 0x2009;
    public const ushort PidJoyConChargingGrip = 0x200E;

    private const string ContainerKey = "System.Devices.ContainerId";
    private readonly SemaphoreSlim _scan = new(1, 1);
    private int _sequence;
    private CancellationTokenSource? _monitoringCts;
    private Task? _monitoringTask;
    private bool _isMonitoring;
    private bool _isDisposed;

    public async Task<IReadOnlyList<BluetoothDeviceModel>> GetDevicesAsync(CancellationToken cancellationToken = default)
    {
        var resultList = new List<BluetoothDeviceModel>();

        if (!await _scan.WaitAsync(0, cancellationToken)) return resultList;
        var byContainer = new Dictionary<Guid, BluetoothDeviceModel>();
        try
        {
            // 1. Scan PnP devices
            string aqs = $"(System.Devices.DeviceInstanceId:~~\"{NintendoVendorId}\" OR System.Devices.DeviceInstanceId:~~\"VID&0002057E\")";
            var props = new[]
            {
                PnpBatteryKey, ContainerKey,
                "System.Devices.Present",
                "System.ItemNameDisplay",
                "System.Devices.Connected"
            };

            var pnpDevices = await DeviceInformation.FindAllAsync(aqs, props, DeviceInformationKind.Device).AsTask(cancellationToken);
            foreach (var dev in pnpDevices)
            {
                if (cancellationToken.IsCancellationRequested) break;
                if (dev.Properties.TryGetValue("System.Devices.Present", out var present) && present is bool isPresent && !isPresent) continue;

                ushort pid = ExtractPid(dev.Id);
                if (!IsNintendoControllerPid(pid)) continue;

                string modelName = GetNintendoModelName(pid);
                int? pnpBattery = null;
                if (dev.Properties.TryGetValue(PnpBatteryKey, out var val) && val != null && int.TryParse(val.ToString(), out int b))
                {
                    if (b is >= 0 and <= 100) pnpBattery = b;
                }

                // Bluetooth HID interface paths omit the radio address. Keep the
                // actual Bluetooth service node for connection checks and identity.
                bool bluetooth = dev.Id.Contains("VID&0002057E", StringComparison.OrdinalIgnoreCase);
                if (bluetooth && !dev.Id.StartsWith(@"BTHENUM\{00001124-", StringComparison.OrdinalIgnoreCase)) continue;
                var model = new BluetoothDeviceModel
                {
                    Id = dev.Id,
                    Name = modelName,
                    ModelName = modelName,
                    DeviceType = DeviceType.Gamepad,
                    BatteryLevel = pnpBattery,
                    IsConnected = dev.Properties["System.Devices.Connected"] is true,
                    BluetoothAddress = BluetoothDeviceModel.ExtractMacAddress(dev.Id),
                    ProviderSource = "Nintendo Switch HID (PnP)",
                    LastUpdated = DateTime.Now
                };

                resultList.Add(model);
                if (dev.Properties[ContainerKey] is Guid key && key != Guid.Empty)
                    byContainer[key] = model;
            }

            // 2. Win32 HID Interface Telemetry Reports
            string hidSelector = $"System.Devices.InterfaceClassGuid:=\"{HidInterfaceGuid}\"";
            var hidDevices = await DeviceInformation.FindAllAsync(hidSelector, new[] { ContainerKey }).AsTask(cancellationToken);

            var nintendoHid = hidDevices
                .Where(d => d.Id.Contains(NintendoVendorId, StringComparison.OrdinalIgnoreCase) ||
                            d.Id.Contains("VID&0002057E", StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (var hidDev in nintendoHid)
            {
                if (cancellationToken.IsCancellationRequested) break;

                ushort pid = ExtractPid(hidDev.Id);
                if (!IsNintendoControllerPid(pid)) continue;

                var parent = hidDev.Properties[ContainerKey] is Guid key ? byContainer.GetValueOrDefault(key) : null;
                bool canRequest = pid == PidProController && parent?.BluetoothAddress > 0 &&
                    hidDev.Id.Contains("VID&0002057E_PID&2009", StringComparison.OrdinalIgnoreCase);
                var telemetry = await QueryHidTelemetryAsync(hidDev.Id, pid, canRequest, cancellationToken);
                if (telemetry == null) continue;
                if (parent == null)
                {
                    parent = new BluetoothDeviceModel
                    {
                        Id = hidDev.Id, Name = telemetry.ModelName, ModelName = telemetry.ModelName,
                        DeviceType = DeviceType.Gamepad, BluetoothAddress = BluetoothDeviceModel.ExtractMacAddress(hidDev.Id)
                    };
                    resultList.Add(parent);
                }
                parent.SwitchBatteryStep = telemetry.Step;
                parent.IsCharging = telemetry.IsCharging;
                parent.ChargeReportedAt = DateTime.Now;
                parent.IsConnected = true;
                parent.ProviderSource = "Nintendo Switch HID (Telemetry)";
                parent.LastUpdated = DateTime.Now;
            }
        }
        catch (Exception ex) { global::System.Diagnostics.Debug.WriteLine(ex.Message); }
        finally { _scan.Release(); }
        return resultList;
    }

    private async Task<NintendoBatteryInfo?> QueryHidTelemetryAsync(string path, ushort pid, bool canRequest, CancellationToken token)
    {
        try
        {
            using var writable = canRequest ? NativeMethods.Open(path, true) : null;
            bool query = writable is { IsInvalid: false };
            using var handle = query ? writable! : NativeMethods.Open(path, false);
            if (handle.IsInvalid || !NativeMethods.HidD_GetPreparsedData(handle, out var data)) return null;
            NativeMethods.HidCaps caps;
            try
            {
                if (NativeMethods.HidP_GetCaps(data, out caps) < 0) return null;
            }
            finally { NativeMethods.HidD_FreePreparsedData(data); }

            if (caps.InputReportByteLength is < 15 or > 4096) return null;
            using var stream = new FileStream(handle, query ? FileAccess.ReadWrite : FileAccess.Read, 1, true);
            byte[] buffer = new byte[caps.InputReportByteLength];
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(1100);
            var pending = stream.ReadAsync(buffer, deadline.Token).AsTask();
            // Prefer a passive full report if Steam or a game already enabled it.
            if (query && caps is { UsagePage: 1, Usage: 5, OutputReportByteLength: 49, InputReportByteLength: 362 })
            {
                await Task.WhenAny(pending, Task.Delay(100, deadline.Token));
                if (!pending.IsCompleted || (await pending >= 3 && buffer[0] == 0x3F))
                {
                    // Request device info (0x02) for its shared battery header.
                    // Neutral rumble, no change of input mode or pairing.
                    byte[] request = new byte[caps.OutputReportByteLength];
                    byte[] header = [1, (byte)(_sequence++ & 15), 0, 1, 0x40, 0x40, 0, 1, 0x40, 0x40, 2];
                    header.CopyTo(request, 0);
                    await stream.WriteAsync(request, deadline.Token);
                }
            }

            while (await pending >= 15)
            {
                if (TryParseNintendoReport(buffer, out int? step, out bool charging) && step.HasValue)
                    return new NintendoBatteryInfo(step.Value, charging, GetNintendoModelName(pid));
                pending = stream.ReadAsync(buffer, deadline.Token).AsTask();
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return null;
    }

    public void StartMonitoring()
    {
        if (_isMonitoring || _isDisposed) return;
        _isMonitoring = true;

        _monitoringCts = new CancellationTokenSource();
        _monitoringTask = Task.Run(() => RunMonitoringLoopAsync(_monitoringCts.Token));
    }

    public void StopMonitoring()
    {
        if (!_isMonitoring) return;
        _isMonitoring = false;

        try
        {
            _monitoringCts?.Cancel();
        }
        catch { }
    }

    private async Task RunMonitoringLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested && !_isDisposed)
        {
            try
            {
                var devices = await GetDevicesAsync(token);
                foreach (var dev in devices)
                {
                    DeviceUpdated?.Invoke(this, dev);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // Silently ignore transient errors
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(20), token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Parses battery-bearing Nintendo Switch HID Input Reports 0x21, 0x30 and 0x31.
    /// Simple HID report 0x3F contains buttons, not battery information.
    /// </summary>
    public static bool TryParseNintendoReport(byte[] report, out int? batteryStep, out bool isCharging)
    {
        batteryStep = null;
        isCharging = false;

        if (report == null || report.Length < 3)
        {
            return false;
        }

        byte reportId = report[0];

        if (reportId is 0x21 or 0x30 or 0x31)
        {
            byte batByte = report[2];
            int nibble = (batByte >> 4) & 0x0F;

            if (nibble > 9) return false;
            isCharging = (nibble & 1) != 0;
            batteryStep = nibble >> 1;
            return true;
        }

        return false;
    }

    public static ushort ExtractPid(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return 0;

        var match = global::System.Text.RegularExpressions.Regex.Match(deviceId, @"PID[_\&]([0-9A-Fa-f]{4})", global::System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (match.Success && ushort.TryParse(match.Groups[1].Value, global::System.Globalization.NumberStyles.HexNumber, null, out ushort pid))
        {
            return pid;
        }

        return 0;
    }

    public static bool IsNintendoControllerPid(ushort pid)
    {
        return pid is PidJoyConL or PidJoyConR or PidProController or PidJoyConChargingGrip;
    }

    public static string GetNintendoModelName(ushort pid)
    {
        return pid switch
        {
            PidJoyConL => "Nintendo Joy-Con (L)",
            PidJoyConR => "Nintendo Joy-Con (R)",
            PidProController => "Nintendo Switch Pro Controller",
            PidJoyConChargingGrip => "Nintendo Joy-Con Charging Grip",
            _ => "Nintendo Switch Controller"
        };
    }

    private static class NativeMethods
    {
        public const uint GENERIC_READ = 0x80000000;
        public const uint FILE_SHARE_READ = 0x00000001;
        public const uint FILE_SHARE_WRITE = 0x00000002;
        public const uint OPEN_EXISTING = 3;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        public static extern SafeFileHandle CreateFile(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        public static SafeFileHandle Open(string path, bool write) =>
            CreateFile(path, GENERIC_READ | (write ? 0x40000000u : 0u),
                FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING,
                0x40000000 /* FILE_FLAG_OVERLAPPED */, IntPtr.Zero);

        [DllImport("hid.dll")]
        public static extern bool HidD_GetPreparsedData(SafeFileHandle device, out IntPtr data);
        [DllImport("hid.dll")]
        public static extern bool HidD_FreePreparsedData(IntPtr data);
        [DllImport("hid.dll")]
        public static extern int HidP_GetCaps(IntPtr data, out HidCaps caps);

        [StructLayout(LayoutKind.Sequential)]
        public struct HidCaps
        {
            public ushort Usage, UsagePage, InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
            public ushort NumberLinkCollectionNodes, NumberInputButtonCaps, NumberInputValueCaps, NumberInputDataIndices;
            public ushort NumberOutputButtonCaps, NumberOutputValueCaps, NumberOutputDataIndices;
            public ushort NumberFeatureButtonCaps, NumberFeatureValueCaps, NumberFeatureDataIndices;
        }
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        StopMonitoring();
        _monitoringCts?.Dispose();
    }
}
