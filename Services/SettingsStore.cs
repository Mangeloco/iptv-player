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
