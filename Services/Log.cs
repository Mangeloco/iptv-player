using System.IO;

namespace IptvPlayer.Services
{
    // Plain-text daily log at %AppData%\IptvPlayer\logs\yyyy-MM-dd.log so "what happened at 22:40 during the match"
    // can be answered after the fact. Never log full stream/API URLs: they contain the line's username and password.
    public static class Log
    {
        private static readonly object Gate = new();
        private static readonly string Dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "IptvPlayer", "logs");
        private static bool _pruned;

        public static string Folder => Dir;

        public static void Write(string message)
        {
            try
            {
                lock (Gate)
                {
                    Directory.CreateDirectory(Dir);
                    if (!_pruned) { _pruned = true; Prune(); }
                    File.AppendAllText(Path.Combine(Dir, $"{DateTime.Now:yyyy-MM-dd}.log"),
                        $"{DateTime.Now:HH:mm:ss.fff}  {message}{Environment.NewLine}");
                }
            }
            catch { /* logging must never break playback */ }
        }

        // "http://host:port/live/user/pass/123.ts" -> "host:port …/123.ts"
        public static string SafeUrl(string url)
        {
            try
            {
                var u = new Uri(url);
                return $"{u.Authority} .../{u.Segments.LastOrDefault()}";
            }
            catch { return "(url)"; }
        }

        private static void Prune()
        {
            try
            {
                foreach (var f in Directory.GetFiles(Dir, "*.log"))
                    if (File.GetLastWriteTime(f) < DateTime.Now.AddDays(-14)) File.Delete(f);
            }
            catch { }
        }
    }
}
