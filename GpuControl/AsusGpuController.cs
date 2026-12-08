// ASUS ATKACPI protocol information derived from G-Helper (https://github.com/seerge/g-helper), GPL-3.0.
// This file is distributed under GPL-3.0-or-later. See LICENSE in this folder.
using System.ComponentModel;
using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AsusGpuControl;

public enum GpuMode { Unknown, Hybrid, Integrated, Dedicated }
public enum SwitchStatus { AlreadyActive, Applied, RestartRequired, Deferred, Unsupported, Failed }
public sealed record GpuState(GpuMode Mode, int Eco, int Mux, bool? ExternalDisplay, bool? ExternalGpu, string? Error = null)
{
    // MUX is the requested boot configuration; it does not prove the live display path.
    public GpuMode ConfiguredMode => Mux == 0 ? GpuMode.Dedicated : Mux == 1 && Eco == 1 ? GpuMode.Integrated : Mux == 1 && Eco == 0 ? GpuMode.Hybrid : GpuMode.Unknown;
}
// Null is unknown, never assume unknown means safe.
public sealed record GpuSafety(bool? DiscreteGpuIdle);
public sealed record SwitchResult(SwitchStatus Status, GpuState State, string Message);

/// <summary>Controls the ASUS ROG/TUF GPU switch through the installed ASUS system driver.
/// ReadState may throw Win32Exception or IOException. No call restarts the computer.</summary>
public sealed class AsusGpuController : IDisposable
{
    private const uint EcoId = 0x00090020, MuxId = 0x00090016, DisplayId = 0x00090030, XgId = 0x00090018;
    private const uint Dsts = 0x53545344, Devs = 0x53564544, Ioctl = 0x0022240C;
    private readonly SafeFileHandle handle;
    private readonly SemaphoreSlim gate = new(1, 1);
    private bool rebootPending;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint access, uint share, nint security, uint creation, uint attributes, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] input, int inputSize, byte[] output, int outputSize, out int returned, nint overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out PowerStatus power);
    [StructLayout(LayoutKind.Sequential)]
    private struct PowerStatus { public byte Ac, Flags, Percent, Reserved; public uint Life, FullLife; }
    private static bool? ReadAcPower() => GetSystemPowerStatus(out var p) ? p.Ac switch { 1 => true, 0 => false, _ => null } : null;

    public AsusGpuController()
    {
        handle = CreateFileW(@"\\.\ATKACPI", 0xC0000000, 3, 0, 3, 0x80, 0);
        // Some recent ASUS drivers do not expose ATKACPI; WMI is tried on demand.
    }

    private int Call(uint method, uint id, int value = 0)
    {
        var input = new byte[16]; var output = new byte[16];
        BitConverter.GetBytes(method).CopyTo(input, 0); BitConverter.GetBytes(8u).CopyTo(input, 4);
        BitConverter.GetBytes(id).CopyTo(input, 8); BitConverter.GetBytes(value).CopyTo(input, 12);
        int nativeError = 0;
        if (!handle.IsInvalid)
        {
            if (DeviceIoControl(handle, Ioctl, input, input.Length, output, output.Length, out int bytes, 0) && bytes >= 4)
                return BitConverter.ToInt32(output, 0);
            nativeError = Marshal.GetLastWin32Error();
        }
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\wmi", "SELECT * FROM AsusAtkWmi_WMNB");
            using var objects = searcher.Get();
            using var wmi = objects.Cast<ManagementObject>().FirstOrDefault() ?? throw new IOException("未找到华硕 WMI 接口。");
            var methodName = method == Dsts ? "DSTS" : method == Devs ? "DEVS" : throw new IOException("未知华硕方法。");
            using var parameters = wmi.GetMethodParameters(methodName);
            parameters["Device_ID"] = id;
            if (method == Devs) parameters["Control_status"] = unchecked((uint)value);
            using var result = wmi.InvokeMethod(methodName, parameters, null);
            return unchecked((int)Convert.ToUInt32(result[method == Dsts ? "device_status" : "result"]));
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or COMException or IOException)
        { throw new IOException($"无法访问华硕显卡接口：ATKACPI 错误 {nativeError}；WMI：{ex.Message}", ex); }
    }
    private int Get(uint id) => Call(Dsts, id) - 65536;
    private bool Set(uint id, int value) => Call(Devs, id, value) == 1;
    private static bool? DecodeDisplay(int value) => value < 0 ? null : ((value >> 4) & value & 0xF) > 0;
    private static bool? DecodeXg(int value) => value < 0 ? null : value == 1;

    public GpuState ReadState()
    {
        int eco = Get(EcoId), mux = Get(MuxId), display = Get(DisplayId), xg = Get(XgId);
        // A MUX=0 register is a boot setting, not proof the reboot has happened.
        GpuMode mode = rebootPending || mux == 0 ? GpuMode.Unknown : mux == 1 && eco == 1 ? GpuMode.Integrated : mux == 1 && eco == 0 ? GpuMode.Hybrid : GpuMode.Unknown;
        return new(mode, eco, mux, DecodeDisplay(display), DecodeXg(xg));
    }

    /// <summary>Manual integrated mode requires a fresh GPU-idle check. The battery policy may
    /// request integrated mode despite active GPU contexts. Unknown external display is deferred.</summary>
    public async Task<SwitchResult> ApplyAsync(GpuMode target, GpuSafety safety, bool? expectedAc = null, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            bool prioritizeBattery = target == GpuMode.Integrated && expectedAc == false;
            GpuState before = ReadState();
            if (target == GpuMode.Unknown) return new(SwitchStatus.Unsupported, before, "未知目标模式。");
            if (before.Mode == target) return new(SwitchStatus.AlreadyActive, before, "已经处于目标模式。");
            if (rebootPending) return new(SwitchStatus.RestartRequired, before, "显卡连接配置已更改；请先重启后再切换。");
            if (before.Mux == 0)
            {
                if (target == GpuMode.Dedicated) return new(SwitchStatus.RestartRequired, before, "已配置独显直连；实际显示路径尚未确认，如刚切换请重启。");
                if (expectedAc.HasValue && ReadAcPower() != expectedAc) return new(SwitchStatus.Deferred, before, "电源状态已变化或未知，暂缓旧规则。");
                if (!Set(MuxId, 1)) return new(SwitchStatus.Failed, ReadState(), "恢复混合模式的指令失败。");
                rebootPending = true;
                return new(SwitchStatus.RestartRequired, ReadState(), "已请求退出独显直连；重启后进入混合模式。需要集显模式时，重启后再切换。");
            }
            if (before.Mode == GpuMode.Unknown) return new(SwitchStatus.Unsupported, before, "无法确定当前 GPU 模式，未执行切换。");
            if (target == GpuMode.Integrated)
            {
                if (!prioritizeBattery && safety.DiscreteGpuIdle != true) return new(SwitchStatus.Deferred, before, "独显正在使用或无法确认空闲；已暂缓切换，未关闭任何程序。");
                if (before.ExternalDisplay != false) return new(SwitchStatus.Deferred, before, "存在外接显示器或无法确认其状态；已暂缓切换。");
                if (before.ExternalGpu == true) return new(SwitchStatus.Deferred, before, "检测到外接显卡；已暂缓切换。");
                if (expectedAc.HasValue && ReadAcPower() != expectedAc) return new(SwitchStatus.Deferred, before, "电源状态已变化或未知，暂缓旧规则。");
                if (!Set(EcoId, 1))
                {
                    var current = ReadState();
                    if (current.Mode == target) return new(SwitchStatus.Applied, current, "已确认切到集显模式。");
                    return prioritizeBattery
                        ? new(SwitchStatus.Deferred, current, "华硕接口暂未接受关闭独显的请求，30 秒后重试。")
                        : new(SwitchStatus.Failed, current, "关闭独显指令失败。");
                }
            }
            else if (target == GpuMode.Hybrid)
            {
                if (expectedAc.HasValue && ReadAcPower() != expectedAc) return new(SwitchStatus.Deferred, before, "电源状态已变化或未知，暂缓旧规则。");
                if (!Set(EcoId, 0)) return new(SwitchStatus.Failed, ReadState(), "启用独显指令失败。");
            }
            else
            {
                if (before.Mux < 0) return new(SwitchStatus.Unsupported, before, "本机未提供独显直连开关。");
                if (before.Eco == 1)
                {
                    if (expectedAc.HasValue && ReadAcPower() != expectedAc) return new(SwitchStatus.Deferred, before, "电源状态已变化或未知，暂缓旧规则。");
                    if (!Set(EcoId, 0)) return new(SwitchStatus.Failed, ReadState(), "无法启用独显，未切换直连。");
                    await Task.Delay(700, cancellationToken);
                    if (ReadState().Eco != 0) return new(SwitchStatus.Failed, ReadState(), "独显启用状态尚未确认，未切换直连。");
                }
                if (expectedAc.HasValue && ReadAcPower() != expectedAc) return new(SwitchStatus.Deferred, before, "电源状态已变化或未知，暂缓旧规则。");
                if (!Set(MuxId, 0)) return new(SwitchStatus.Failed, ReadState(), "独显直连指令失败。");
                rebootPending = true;
                return new(SwitchStatus.RestartRequired, ReadState(), "已请求独显直连；重启后生效。");
            }
            var after = before;
            int maxReads = prioritizeBattery ? 4 : 1;
            for (int i = 0; i < maxReads; i++)
            {
                await Task.Delay(700, cancellationToken);
                after = ReadState();
                if (after.Mode == target) return new(SwitchStatus.Applied, after, prioritizeBattery ? "已确认切到集显模式。" : "已切换。");
            }
            return prioritizeBattery
                ? new(SwitchStatus.Deferred, after, "已请求关闭独显，尚未回读到集显模式，30 秒后重试。")
                : new(SwitchStatus.Failed, after, "指令已发送，但未验证目标模式；请检查设备状态。");
        }
        catch (Exception ex) when (ex is Win32Exception or IOException)
        {
            return new(SwitchStatus.Failed, new(GpuMode.Unknown, -1, -1, null, null, ex.Message), ex.Message);
        }
        finally { gate.Release(); }
    }
    public void Dispose() { handle.Dispose(); gate.Dispose(); }
}
