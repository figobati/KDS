using Kds.App.Core;
using Xunit;

namespace Kds.App.Tests;

/// <summary>显示器排序与选屏优先级（设计 §3.4）：主屏第 1，其余按 (left, top, ordinal) 升序。</summary>
public sealed class MonitorOrderTests
{
    private static MonitorDescriptor M(string device, bool primary, int left, int top, int ordinal) =>
        new(device, primary, left, top, left + 1920, top + 1080, ordinal);

    [Fact]
    public void MonitorOrder_PrimaryFirstThenCoordinateOrder()
    {
        // 主屏不是坐标最左（DISPLAY2 为主屏在 1920,0），另有坐标为负的左侧屏
        var monitors = new[]
        {
            M(@"\\.\DISPLAY2", primary: true, left: 1920, top: 0, ordinal: 2),
            M(@"\\.\DISPLAY1", primary: false, left: 0, top: 0, ordinal: 1),
            M(@"\\.\DISPLAY3", primary: false, left: 0, top: 1080, ordinal: 3),
            M(@"\\.\DISPLAY4", primary: false, left: -1280, top: 0, ordinal: 4),
        };

        var sorted = MonitorOrder.Sort(monitors);

        Assert.Equal(new[] { @"\\.\DISPLAY2", @"\\.\DISPLAY4", @"\\.\DISPLAY1", @"\\.\DISPLAY3" }, sorted.Select(m => m.DeviceName));
        Assert.True(sorted[0].IsPrimary);

        // 同坐标按 szDevice ordinal 升序
        var tie = new[]
        {
            M(@"\\.\DISPLAY5", false, 0, 0, 5),
            M(@"\\.\DISPLAY1", false, 0, 0, 1),
        };
        Assert.Equal(new[] { @"\\.\DISPLAY1", @"\\.\DISPLAY5" }, MonitorOrder.Sort(tie).Select(m => m.DeviceName));

        // 向导展示文案
        Assert.Equal(@"1 · 主屏 · \\.\DISPLAY2 · 1920×1080", MonitorOrder.FormatLabel(1, sorted[0]));
        Assert.Equal(@"2 · \\.\DISPLAY4 · 1920×1080", MonitorOrder.FormatLabel(2, sorted[1]));

        // 优先级：--monitor 设备名 > profile 设备名 > profile 序号 > 主屏
        var byCliDevice = MonitorOrder.Resolve(monitors, MonitorSelection.TryParse(@"\\.\display1", out var sel1, out _) ? sel1 : null, @"\\.\DISPLAY4", 2);
        Assert.Equal(@"\\.\DISPLAY1", byCliDevice.Target!.DeviceName);
        Assert.False(byCliDevice.IsMissing);

        // --monitor 序号（按排序后 1 基：2 = DISPLAY4）
        Assert.True(MonitorSelection.TryParse("2", out var selIndex, out _));
        var byCliIndex = MonitorOrder.Resolve(monitors, selIndex, @"\\.\DISPLAY4", 1);
        Assert.Equal(@"\\.\DISPLAY4", byCliIndex.Target!.DeviceName);

        // 无 CLI 覆盖 → profile MonitorDeviceName 优先于 MonitorIndex
        var byProfileDevice = MonitorOrder.Resolve(monitors, null, @"\\.\DISPLAY3", 2);
        Assert.Equal(@"\\.\DISPLAY3", byProfileDevice.Target!.DeviceName);

        // 无设备名 → profile MonitorIndex（1 = 主屏 DISPLAY2）
        var byProfileIndex = MonitorOrder.Resolve(monitors, null, null, 1);
        Assert.Equal(@"\\.\DISPLAY2", byProfileIndex.Target!.DeviceName);

        // 什么都没指定 → 主屏
        var byDefault = MonitorOrder.Resolve(monitors, null, null, null);
        Assert.Equal(@"\\.\DISPLAY2", byDefault.Target!.DeviceName);
        Assert.False(byDefault.IsMissing);

        // 显式目标不存在 → IsMissing=true 且不降级主屏（E15）
        var missingDevice = MonitorOrder.Resolve(monitors, MonitorSelection.TryParse(@"\\.\DISPLAY9", out var sel9, out _) ? sel9 : null, null, null);
        Assert.Null(missingDevice.Target);
        Assert.True(missingDevice.IsMissing);
        Assert.Equal(@"\\.\DISPLAY9", missingDevice.Requested);

        var missingIndex = MonitorOrder.Resolve(monitors, null, null, 5);
        Assert.Null(missingIndex.Target);
        Assert.True(missingIndex.IsMissing);

        var missingProfileDevice = MonitorOrder.Resolve(monitors, null, @"\\.\DISPLAY7", 1);
        Assert.Null(missingProfileDevice.Target);
        Assert.True(missingProfileDevice.IsMissing);

        // --monitor 非法格式
        Assert.False(MonitorSelection.TryParse("0", out _, out _));
        Assert.False(MonitorSelection.TryParse("abc", out _, out _));
        Assert.False(MonitorSelection.TryParse(@"\\.\DISPLAYx", out _, out _));
        Assert.True(MonitorSelection.IsDeviceName(@"\\.\display12"));
    }
}
