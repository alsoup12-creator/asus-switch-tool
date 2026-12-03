using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace AsusMonitor.Sensors;

// Windows GPU Engine counters identify an adapter by DXGI LUID and report an
// engine instance per process. This never uses NVML and does not poll the dGPU.
internal sealed class GpuEngineMonitor : IDisposable
{
    private IntPtr query, counter;
    private string? amdLuid;

    public void Start()
    {
        amdLuid = FindAmdLuid();
        if (amdLuid is null || PdhOpenQuery(null, IntPtr.Zero, out query) != 0) return;
        if (PdhAddEnglishCounter(query, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out counter) != 0)
        { Dispose(); return; }
        PdhCollectQueryData(query);
    }

    public double? ReadIntegratedGpuPercent()
    {
        if (query == IntPtr.Zero || counter == IntPtr.Zero || amdLuid is null || PdhCollectQueryData(query) != 0) return null;
        uint size = 0, count = 0;
        const uint moreData = 0x800007D2;
        uint status = PdhGetFormattedCounterArray(counter, 0x00000200, ref size, ref count, IntPtr.Zero);
        if (status != moreData || size == 0 || size > 8_000_000) return null;
        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (PdhGetFormattedCounterArray(counter, 0x00000200, ref size, ref count, buffer) != 0) return null;
            int stride = Marshal.SizeOf<CounterItem>();
            var byEngine = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            bool seen = false;
            for (int i = 0; i < count; i++)
            {
                var item = Marshal.PtrToStructure<CounterItem>(buffer + i * stride);
                string? name = Marshal.PtrToStringUni(item.Name);
                if (name == null || !name.Contains(amdLuid, StringComparison.OrdinalIgnoreCase) || item.Status > 1 || !double.IsFinite(item.Value)) continue;
                // A 3D engine may have separate entries for each process. Sum each
                // engine's processes, then choose its busiest engine like Task Manager.
                var match = Regex.Match(name, @"eng_\d+_engtype_(.+)$", RegexOptions.IgnoreCase);
                if (!match.Success) continue;
                string engine = match.Value;
                byEngine.TryGetValue(engine, out var previous);
                byEngine[engine] = previous + Math.Max(0, item.Value);
                seen = true;
            }
            return seen ? Math.Clamp(byEngine.Values.Max(), 0, 100) : null;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static string? FindAmdLuid()
    {
        IntPtr factory = IntPtr.Zero;
        try
        {
            var iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387"); // IDXGIFactory1
            if (CreateDXGIFactory1(ref iid, out factory) < 0 || factory == IntPtr.Zero) return null;
            var enumAdapters = GetMethod<EnumAdapters1>(factory, 12);
            for (uint i = 0; i < 32; i++)
            {
                if (enumAdapters(factory, i, out IntPtr adapter) < 0 || adapter == IntPtr.Zero) break;
                try
                {
                    var getDesc = GetMethod<GetDesc1>(adapter, 10);
                    if (getDesc(adapter, out var desc) >= 0 && desc.VendorId == 0x1002)
                        return $"luid_0x{unchecked((uint)desc.LuidHigh):x8}_0x{desc.LuidLow:x8}";
                }
                finally { Marshal.Release(adapter); }
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or SEHException) { }
        finally { if (factory != IntPtr.Zero) Marshal.Release(factory); }
        return null;
    }

    private static T GetMethod<T>(IntPtr instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));

    public void Dispose() { if (query != IntPtr.Zero) PdhCloseQuery(query); query = counter = IntPtr.Zero; }

    [StructLayout(LayoutKind.Sequential)] private struct CounterItem { public IntPtr Name; public uint Status; public double Value; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct AdapterDesc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId, DeviceId, SubSysId, Revision;
        public UIntPtr DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public uint LuidLow; public int LuidHigh; public uint Flags;
    }
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int EnumAdapters1(IntPtr self, uint index, out IntPtr adapter);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetDesc1(IntPtr self, out AdapterDesc1 desc);
    [DllImport("dxgi.dll")] private static extern int CreateDXGIFactory1(ref Guid iid, out IntPtr factory);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhOpenQuery(string? data, IntPtr user, out IntPtr query);
    [DllImport("pdh.dll", EntryPoint = "PdhAddEnglishCounterW", CharSet = CharSet.Unicode)] private static extern uint PdhAddEnglishCounter(IntPtr query, string path, IntPtr user, out IntPtr counter);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterArrayW")] private static extern uint PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint size, ref uint count, IntPtr items);
    [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(IntPtr query);
}
