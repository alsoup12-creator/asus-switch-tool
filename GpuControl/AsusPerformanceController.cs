// ASUS protocol and mode IDs based on G-Helper, https://github.com/seerge/g-helper
// SPDX-License-Identifier: GPL-3.0-or-later. See LICENSE in this folder.
using System.ComponentModel;
using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AsusGpuControl;

public enum PerformanceMode { Unknown = -1, Performance = 0, Turbo = 1, Silent = 2 }
public enum PerformanceStatus { Requested, Unsupported, Deferred, Failed }
// Raw is a DSTS response, not verified current mode. Some firmware returns capability constants.
public sealed record PerformanceState(PerformanceMode Mode, int Raw, bool? IsOnAcPower, string? Model, string? Error = null);
public sealed record PerformanceResult(PerformanceStatus Status, PerformanceState State, string Message);

/// <summary>ASUS ROG/TUF thermal-policy presets. ReadState does not infer active mode from DSTS.
/// A successful command response indicates acceptance, not confirmation of the actual fan/power policy.</summary>
public sealed class AsusPerformanceController : IDisposable
{
    private const uint PolicyId = 0x00120075, Dsts = 0x53545344, Devs = 0x53564544, Ioctl = 0x0022240C;
    private const uint ChargerId = 0x0012006C;
    private readonly SafeFileHandle handle;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly (bool Supported, string? Model) device = IdentifyDevice();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint creation, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] input, int inputSize, byte[] output, int outputSize, out int returned, nint overlapped);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out PowerStatus power);
    [StructLayout(LayoutKind.Sequential)] private struct PowerStatus { public byte Ac, Flags, Percent, Reserved; public uint Life, FullLife; }
    private static bool? OnAc() => GetSystemPowerStatus(out var p) ? p.Ac switch { 1 => true, 0 => false, _ => null } : null;

    private static (bool, string?) IdentifyDevice()
    {
        try
        {
            using var query = new ManagementObjectSearcher("SELECT Manufacturer, Model FROM Win32_ComputerSystem");
            using var matches = query.Get();
            using var item = matches.Cast<ManagementObject>().FirstOrDefault();
            string? vendor = item?["Manufacturer"]?.ToString(), model = item?["Model"]?.ToString();
            bool asus = vendor?.Contains("ASUS", StringComparison.OrdinalIgnoreCase) == true;
            bool tufOrRog = model?.Contains("TUF", StringComparison.OrdinalIgnoreCase) == true || model?.Contains("ROG", StringComparison.OrdinalIgnoreCase) == true;
            return (asus && tufOrRog, model);
        }
        catch { return (false, null); }
    }

    public AsusPerformanceController() => handle = CreateFileW(@"\\.\ATKACPI", 0xC0000000, 3, 0, 3, 0x80, 0);

    private int Call(uint method, int value = 0, uint deviceId = PolicyId)
    {
        byte[] input = new byte[16], output = new byte[16];
        BitConverter.GetBytes(method).CopyTo(input, 0); BitConverter.GetBytes(8u).CopyTo(input, 4);
        BitConverter.GetBytes(deviceId).CopyTo(input, 8); BitConverter.GetBytes(value).CopyTo(input, 12);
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
            string methodName = method == Dsts ? "DSTS" : "DEVS";
            using var parameters = wmi.GetMethodParameters(methodName);
            parameters["Device_ID"] = deviceId;
            if (method == Devs) parameters["Control_status"] = unchecked((uint)value);
            using var result = wmi.InvokeMethod(methodName, parameters, null);
            return unchecked((int)Convert.ToUInt32(result[method == Dsts ? "device_status" : "result"]));
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or COMException or IOException)
        { throw new IOException($"无法访问华硕运行模式接口：ATKACPI 错误 {nativeError}；WMI：{ex.Message}", ex); }
    }

    public int? ReadChargerMode()
    {
        if (!device.Supported) return null;
        try
        {
            return Call(Dsts, deviceId: ChargerId) switch
            {
                1 or 0x10001 => 1,
                2 or 0x10002 => 2,
                3 or 0x10003 => 3,
                _ => null
            };
        }
        catch (Exception ex) when (ex is IOException or Win32Exception) { return null; }
    }

    public PerformanceState ReadState()
    {
        if (!device.Supported) return new(PerformanceMode.Unknown, -1, OnAc(), device.Model, "未确认支持华硕 ROG/TUF 运行模式。");
        try { return new(PerformanceMode.Unknown, Call(Dsts) - 65536, OnAc(), device.Model); }
        catch (Exception ex) when (ex is IOException or Win32Exception) { return new(PerformanceMode.Unknown, -1, OnAc(), device.Model, ex.Message); }
    }

    public async Task<PerformanceResult> ApplyAsync(PerformanceMode target, bool? expectedAc = null, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var before = ReadState();
            if (before.Error != null || before.Raw < 0)
                return new(PerformanceStatus.Unsupported, before, before.Error ?? "设备未提供运行模式接口。");
            if (target is not (PerformanceMode.Silent or PerformanceMode.Performance or PerformanceMode.Turbo))
                return new(PerformanceStatus.Unsupported, before, "未知运行模式。");
            if (target == PerformanceMode.Turbo && OnAc() != true)
                return new(PerformanceStatus.Deferred, before, "增强模式需要确认已接通电源。");
            cancellationToken.ThrowIfCancellationRequested();
            // Auto-switch callers pass the expected supply. A changed or unknown supply
            // must cancel this stale request immediately before the device write.
            if (expectedAc.HasValue && OnAc() != expectedAc)
                return new(PerformanceStatus.Deferred, ReadState(), "电源状态已变化或未知，暂缓旧规则。 ");
            if (target == PerformanceMode.Turbo && OnAc() != true)
                return new(PerformanceStatus.Deferred, ReadState(), "增强模式需要确认已接通电源。");
            if (Call(Devs, (int)target) != 1)
                return new(PerformanceStatus.Failed, ReadState(), "华硕驱动未接受运行模式指令。");
            // DSTS may be a capability response, so do not label the requested state as verified.
            return new(PerformanceStatus.Requested, ReadState(), "已发送运行模式指令；当前模式需要另行确认。");
        }
        catch (Exception ex) when (ex is IOException or Win32Exception)
        { return new(PerformanceStatus.Failed, new(PerformanceMode.Unknown, -1, OnAc(), device.Model, ex.Message), ex.Message); }
        finally { gate.Release(); }
    }

    public void Dispose() { handle.Dispose(); gate.Dispose(); }
}
