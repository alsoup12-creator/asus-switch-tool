using System.Runtime.InteropServices;

namespace AsusMonitor;

internal static class InternalDisplayRefresh
{
    // QDC_ONLY_ACTIVE_PATHS. These layouts follow the Windows SDK structs.
    private const uint ActivePaths = 2;
    private const int CurrentSettings = -1;
    private const uint DisplayFrequency = 0x00400000;
    private const uint UpdateRegistry = 1;

    internal static (int Current, int[] Rates) Read()
    {
        string? display = FindInternalDisplay();
        return display is not null && ReadMode(display, CurrentSettings, out var current)
            ? (current.Frequency, ReadRates(display, current))
            : (0, []);
    }

    internal static (bool Applied, string Message) Apply(bool highest, Func<bool> stillCurrent, int? manualRate = null)
    {
        string? display = FindInternalDisplay();
        if (display is null || !ReadMode(display, CurrentSettings, out var current))
            return (false, "内屏当前不可单独调整");

        var rates = ReadRates(display, current);
        if (manualRate.HasValue && !rates.Contains(manualRate.Value))
            return (false, "当前显示模式已不支持所选刷新率");
        int target = manualRate ?? (highest ? rates.LastOrDefault() : rates.LastOrDefault(rate => rate is 59 or 60));
        if (target == 0) return (false, highest ? "未找到当前分辨率可用的刷新率" : "当前分辨率没有 60 Hz 档位");
        if (!stillCurrent()) return (false, "供电状态变化，等待重新确认");
        bool Matches(int frequency) => frequency == target ||
            (!manualRate.HasValue && !highest && frequency is 59 or 60);
        if (Matches(current.Frequency))
            return (true, $"内屏 {current.Frequency} Hz");

        // Recheck topology before a write. Mirrored displays share one source.
        if (FindInternalDisplay() != display) return (false, "显示连接变化，等待重新确认");
        if (!stillCurrent()) return (false, "供电状态变化，等待重新确认");
        current.Frequency = target;
        current.Fields |= DisplayFrequency;
        int result = ChangeDisplaySettingsExW(display, ref current, 0, UpdateRegistry, 0);
        if (result != 0) return (false, $"内屏刷新率切换失败（{result}）");
        if (ReadMode(display, CurrentSettings, out var actual) &&
            Matches(actual.Frequency))
            return (true, $"内屏 {actual.Frequency} Hz");
        return (false, $"内屏 {target} Hz 待回读确认");
    }

    private static int[] ReadRates(string display, DevMode current)
    {
        var rates = new SortedSet<int>();
        for (int index = 0; ReadMode(display, index, out var mode); index++)
        {
            if (mode.Width == current.Width && mode.Height == current.Height &&
                mode.BitsPerPixel == current.BitsPerPixel && mode.Orientation == current.Orientation &&
                mode.DisplayFlags == current.DisplayFlags && mode.Frequency > 1)
                rates.Add(mode.Frequency);
        }
        return rates.ToArray();
    }

    private static bool ReadMode(string display, int index, out DevMode mode)
    {
        mode = new DevMode { Size = (ushort)Marshal.SizeOf<DevMode>() };
        return EnumDisplaySettingsW(display, index, ref mode);
    }

    private static string? FindInternalDisplay()
    {
        if (GetDisplayConfigBufferSizes(ActivePaths, out uint pathCount, out uint modeCount) != 0)
            return null;
        var paths = new DisplayPath[pathCount];
        if (QueryDisplayConfig(ActivePaths, ref pathCount, paths, ref modeCount, new ModeInfo[modeCount], 0) != 0)
            return null;
        var active = paths.Take((int)pathCount).ToArray();
        var panels = active.Where(path => path.Technology is 6 or 11 or 13 or 0x80000000).ToArray();
        if (panels.Length != 1) return null;
        var panel = panels[0];
        if (active.Count(path => path.Adapter == panel.Adapter && path.SourceId == panel.SourceId) != 1)
            return null;
        var source = new SourceName { Type = 1, Size = (uint)Marshal.SizeOf<SourceName>(), Adapter = panel.Adapter, Id = panel.SourceId };
        return DisplayConfigGetDeviceInfo(ref source) == 0 ? source.Name : null;
    }

    [StructLayout(LayoutKind.Explicit, Size = 72)]
    private struct DisplayPath
    {
        [FieldOffset(0)] public long Adapter;
        [FieldOffset(8)] public uint SourceId;
        [FieldOffset(36)] public uint Technology;
    }

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct ModeInfo { [FieldOffset(16)] public ulong ModeUnion; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 4)]
    private struct SourceName
    {
        public uint Type;
        public uint Size;
        public long Adapter;
        public uint Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
    }

    [StructLayout(LayoutKind.Explicit, Size = 220)]
    private struct DevMode
    {
        [FieldOffset(68)] public ushort Size;
        [FieldOffset(72)] public uint Fields;
        [FieldOffset(84)] public uint Orientation;
        [FieldOffset(168)] public uint BitsPerPixel;
        [FieldOffset(172)] public uint Width;
        [FieldOffset(176)] public uint Height;
        [FieldOffset(180)] public uint DisplayFlags;
        [FieldOffset(184)] public int Frequency;
    }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint paths, [Out] DisplayPath[] pathArray,
        ref uint modes, [Out] ModeInfo[] modeArray, nint topology);
    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref SourceName source);
    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplaySettingsW(string display, int index, ref DevMode mode);
    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsExW(string display, ref DevMode mode, nint window, uint flags, nint param);
}
