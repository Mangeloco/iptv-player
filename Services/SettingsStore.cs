using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Newtonsoft.Json;

namespace IptvPlayer.Services
{
    public class AppSettings
    {
        public double Volume { get; set; } = 80;
        public bool InfoPanelVisible { get; set; } = false;
        public string LastTab { get; set; } = "Live";
        public string LastCategoryId { get; set; } = "";
        public string LastStreamId { get; set; } = "";
        public string LastProfileKey { get; set; } = "";

        /// <summary>VLC network cache for live/VOD in ms. Bigger = rides out longer provider hiccups, slower zapping.</summary>
        public int BufferMs { get; set; } = 5000;

        /// <summary>Play live channels through the local cut-proof relay (recommended). false = VLC talks to the provider directly.</summary>
        public bool UseRelay { get; set; } = true;

        /// <summary>Live: move to the channel's [BK]/[BK1]... copy by itself when the current feed keeps cutting.</summary>
        public bool AutoSwitchFeeds { get; set; } = true;

        /// <summary>Look for a new release at startup (at most every 12 h) and offer it; never installs on its own.</summary>
        public bool AutoCheckUpdates { get; set; } = true;
        public DateTime LastUpdateCheckUtc { get; set; }
    }

    public static class SettingsStore
    {
        private static string FilePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "IptvPlayer", "settings.json");

        public static AppSettings Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return new AppSettings();
                return JsonConvert.DeserializeObject<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
            }
            catch { return new AppSettings(); }
        }

        public static void Save(AppSettings s)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.WriteAllText(FilePath, JsonConvert.SerializeObject(s, Formatting.Indented));
            }
            catch { /* non-critical */ }
        }
    }

    public static class WindowHelper
    {
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        // Dark title bar (Windows 10 20H1+ / Server 2022). Silently no-ops elsewhere.
        public static void ApplyDarkTitleBar(Window w)
        {
            try
            {
                var hwnd = new WindowInteropHelper(w).Handle;
                if (hwnd == IntPtr.Zero) return;
                int on = 1;
                DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int));
            }
            catch { }
        }
    }
}
