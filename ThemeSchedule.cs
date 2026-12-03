using System;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace AsusMonitor
{
    internal sealed class Schedule
    {
        public readonly bool Enabled;
        public readonly int LightMinute;
        public readonly int DarkMinute;

        public Schedule(bool enabled, int lightMinute, int darkMinute)
        {
            if (lightMinute < 0 || lightMinute >= 1440 || darkMinute < 0 || darkMinute >= 1440 || lightMinute == darkMinute)
                throw new ArgumentException("深色的开始和结束时间必须不同。");
            Enabled = enabled;
            LightMinute = lightMinute;
            DarkMinute = darkMinute;
        }

        public bool IsLight(int minute)
        {
            return LightMinute < DarkMinute
                ? minute >= LightMinute && minute < DarkMinute
                : minute >= LightMinute || minute < DarkMinute;
        }

        public DateTime NextChange(DateTime now)
        {
            bool light = IsLight(now.Hour * 60 + now.Minute);
            DateTime next = now.Date.AddMinutes(light ? DarkMinute : LightMinute);
            return next > now ? next : next.AddDays(1);
        }

        public static string Format(int minute)
        {
            return TimeSpan.FromMinutes(minute).ToString(@"hh\:mm", CultureInfo.InvariantCulture);
        }
    }

    internal sealed class WindowsSettings
    {
        internal const string Personalize = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
        private const string Apps = "AppsUseLightTheme";
        private const string SystemTheme = "SystemUsesLightTheme";

        private readonly string themePath;
        private readonly string preferencesPath;

        public WindowsSettings(string themePath = Personalize, string preferencesPath = @"Software\AsusMonitor\DayNightTheme")
        {
            this.themePath = themePath;
            this.preferencesPath = preferencesPath;
        }

        public Schedule Load()
        {
            using (RegistryKey? key = Registry.CurrentUser.OpenSubKey(preferencesPath) ?? Registry.CurrentUser.OpenSubKey(@"Software\DayNightTheme"))
            {
                string? value = key?.GetValue("Schedule") as string;
                string[] parts = (value ?? "").Split('|');
                int light, dark;
                if (parts.Length == 3 && (parts[0] == "1" || parts[0] == "0") &&
                    int.TryParse(parts[1], out light) && int.TryParse(parts[2], out dark) &&
                    light >= 0 && light < 1440 && dark >= 0 && dark < 1440 && light != dark)
                    return new Schedule(parts[0] == "1", light, dark);
            }
            return new Schedule(false, 420, 1380);
        }

        public void Save(Schedule schedule)
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(preferencesPath))
            {
                key.SetValue("Schedule", string.Format(CultureInfo.InvariantCulture, "{0}|{1}|{2}",
                    schedule.Enabled ? 1 : 0, schedule.LightMinute, schedule.DarkMinute));
            }
        }

        public bool? ReadTheme()
        {
            using (RegistryKey? key = Registry.CurrentUser.OpenSubKey(themePath))
            {
                int apps = ReadFlag(key, Apps);
                int system = ReadFlag(key, SystemTheme);
                return apps == system ? (bool?)(apps == 1) : null;
            }
        }

        public void ApplyTheme(bool light)
        {
            int setting = light ? 1 : 0;
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(themePath))
            {
                if (ReadFlag(key, Apps) != setting || key.GetValue(Apps) == null)
                    key.SetValue(Apps, setting, RegistryValueKind.DWord);
                if (ReadFlag(key, SystemTheme) != setting || key.GetValue(SystemTheme) == null)
                    key.SetValue(SystemTheme, setting, RegistryValueKind.DWord);
            }
            if (themePath == Personalize)
            {
                IntPtr ignored;
                SendMessageTimeout(new IntPtr(0xffff), 0x001a, IntPtr.Zero, "ImmersiveColorSet", 0x0002, 100, out ignored);
            }
        }

        private static int ReadFlag(RegistryKey? key, string name)
        {
            return key != null && Equals(key.GetValue(name), 0) ? 0 : 1;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam,
            string lParam, uint flags, uint timeout, out IntPtr result);
    }
}
