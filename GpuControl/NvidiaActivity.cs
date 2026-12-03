// SPDX-License-Identifier: GPL-3.0-or-later
using System.Runtime.InteropServices;
namespace AsusGpuControl;

public sealed record GpuActivity(bool? IsIdle, uint GraphicsContexts, uint ComputeContexts, string Message);

/// <summary>Checks whether NVIDIA GPUs have graphics or compute contexts. Unknown is never safe.
/// A context may start after this check; as with all polling there is a race before firmware transition.</summary>
public static class NvidiaActivity
{
    private const int Success = 0, InsufficientSize = 7;
    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int nvmlInit_v2();
    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int nvmlShutdown();
    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int nvmlDeviceGetCount_v2(out uint count);
    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out nint handle);
    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int nvmlDeviceGetGraphicsRunningProcesses_v3(nint handle, ref uint count, nint processes);
    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int nvmlDeviceGetComputeRunningProcesses_v3(nint handle, ref uint count, nint processes);

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo { public uint Pid; public ulong UsedMemory; public uint GpuInstance; public uint ComputeInstance; }
    private static (int Status, uint Count) CountContexts(nint gpu, bool graphics)
    {
        uint size = 32;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            nint buffer = Marshal.AllocHGlobal(checked((int)size * Marshal.SizeOf<ProcessInfo>()));
            try
            {
                uint count = size;
                int status = graphics ? nvmlDeviceGetGraphicsRunningProcesses_v3(gpu, ref count, buffer)
                                      : nvmlDeviceGetComputeRunningProcesses_v3(gpu, ref count, buffer);
                if (status == Success) return (status, count);
                if (status != InsufficientSize || count > 100000) return (status, 0);
                size = Math.Max(count, size * 2);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        return (InsufficientSize, 0);
    }

    public static GpuActivity Check()
    {
        bool initialized = false;
        try
        {
            int status = nvmlInit_v2();
            if (status != Success) return new(null, 0, 0, $"无法初始化 NVIDIA 驱动查询（{status}）。");
            initialized = true;
            status = nvmlDeviceGetCount_v2(out uint devices);
            if (status != Success || devices == 0) return new(null, 0, 0, $"无法确认 NVIDIA 设备（{status}）。");
            uint graphics = 0, compute = 0;
            for (uint i = 0; i < devices; i++)
            {
                status = nvmlDeviceGetHandleByIndex_v2(i, out nint gpu);
                if (status != Success) return new(null, graphics, compute, $"无法读取 NVIDIA 设备（{status}）。");
                var (gs, g) = CountContexts(gpu, true);
                var (cs, c) = CountContexts(gpu, false);
                if (gs != Success || cs != Success)
                    return new(null, graphics, compute, $"无法可靠检测显卡占用（图形 {gs}，计算 {cs}）。");
                graphics += g; compute += c;
            }
            bool idle = graphics == 0 && compute == 0;
            return new(idle, graphics, compute, idle ? "未检测到 NVIDIA 图形或计算上下文。" : $"独显仍有图形上下文 {graphics}、计算上下文 {compute}。");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        { return new(null, 0, 0, $"NVIDIA 检测不可用：{ex.Message}"); }
        finally { if (initialized) nvmlShutdown(); }
    }
}
