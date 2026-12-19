extern alias MonitorApp;

using System;
using Xunit;
using AppDevice = MonitorApp::BluetoothBatteryMonitor.App.Models.BluetoothDeviceModel;
using Trend = MonitorApp::BluetoothBatteryMonitor.App.Models.BatteryTrend;
using Engine = MonitorApp::BluetoothBatteryMonitor.App.Services.Bluetooth.BluetoothBatteryEngine;
using Nintendo = MonitorApp::BluetoothBatteryMonitor.App.Services.Bluetooth.NintendoSwitchBatteryProvider;
using Logitech = MonitorApp::BluetoothBatteryMonitor.App.Services.Bluetooth.LogitechHidBatteryProvider;

namespace BluetoothBatteryMonitor.Tests;

public class BatteryTelemetryTests
{
    [Theory]
    [InlineData(0x40, false)]
    [InlineData(0x50, true)]
    public void SwitchInfoReply_ChargeBitDoesNotChangeLevel(byte header, bool charging)
    {
        byte[] report = new byte[362];
        report[0] = 0x21;
        report[2] = header;
        report[13] = 0x82;
        report[14] = 0x02;
        Assert.True(Nintendo.TryParseNintendoReport(report, out var step, out var isCharging));
        Assert.Equal(2, step);
        Assert.Equal(charging, isCharging);
        var model = new AppDevice { SwitchBatteryStep = step };
        Assert.Equal("Low", model.SwitchBatteryText);
        Assert.Null(model.EffectiveBatteryLevel);
    }

    [Fact]
    public void SwitchInvalidLevel_IsNotFull()
    {
        Assert.False(Nintendo.TryParseNintendoReport([0x21, 0, 0xF0], out _, out _));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(4, true)]
    public void MxBatteryStatus_UsesStatusByteInsteadOfThreshold(byte code, bool charging)
    {
        byte[] reply = [0x11, 0xFF, 7, 0x0D, 50, 20, code];
        Assert.True(Logitech.TryParseLogitechBatteryReport(reply, out var info));
        Assert.Equal(50, info!.Level);
        Assert.Equal(charging, info.IsCharging);
    }

    [Fact]
    public void PercentageRefresh_DoesNotMaskNewerChargeReading()
    {
        var time = DateTime.Now;
        var mouse = new AppDevice { BatteryLevel = 50, ChargeReportedAt = time, IsCharging = true };
        Engine.MergeDualModePair(mouse, new AppDevice { BatteryLevel = 50, LastUpdated = time.AddSeconds(3) });
        Assert.True(mouse.ChargeReported);
        Assert.True(mouse.IsCharging);
        Engine.MergeDualModePair(mouse, new AppDevice { BatteryLevel = 50, ChargeReportedAt = time.AddSeconds(2) });
        Assert.True(mouse.ChargeReported);
        Assert.False(mouse.IsCharging);
    }

    [Fact]
    public void KeyboardTrend_RequiresTwoSmallRisesAndExpires()
    {
        var trend = new Trend();
        var time = DateTime.Now;
        bool Sample(int level, int minute) => trend.Observe(level, time.AddMinutes(minute), time.AddMinutes(minute));
        Assert.False(Sample(60, 0));
        Assert.False(Sample(61, 1));
        Assert.False(Sample(61, 2));
        Assert.True(Sample(62, 3));
        Assert.False(Sample(62, 8));
        Assert.False(Sample(61, 9));
        Assert.False(Sample(90, 10));
        Assert.False(Sample(91, 11));
        Assert.True(Sample(92, 12));
        Assert.False(Sample(91, 13));
        Assert.False(Sample(98, 14));
        Assert.False(Sample(99, 15));
        Assert.False(Sample(100, 16));
    }
}
