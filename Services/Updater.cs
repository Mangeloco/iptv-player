using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using Newtonsoft.Json.Linq;

namespace IptvPlayer.Services
{
    public sealed record UpdateInfo(Version Version, string Tag, string? SetupUrl, string? SetupName,
        string? ZipUrl, string? ZipName, string? SumsUrl, string Notes, string PageUrl);

    public sealed class UpdateFeedException : Exception { public UpdateFeedException(string m) : base(m) { } }

    /// <summary>
    /// In-app updates from GitHub Releases (the same assets the release workflow publishes:
    /// IptvPlayer-Setup-X.Y.Z.exe, IptvPlayer-X.Y.Z-portable-win-x64.zip, SHA256SUMS.txt).
    /// Installed copies run the setup silently; portable copies swap their folder after the app exits.
    /// IPTVPLAYER_UPDATE_URL overrides the feed (tests point it at the mock panel).
    /// </summary>
    public static class Updater
    {
        public const string Repo = "Mangeloco/iptv-player";
        private static readonly HttpClient Http = CreateHttp();

        private static HttpClient CreateHttp()
        {
            var h = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = true, ConnectTimeout = TimeSpan.FromSeconds(10) })
            { Timeout = TimeSpan.FromMinutes(10) };
            h.DefaultRequestHeaders.UserAgent.ParseAdd($"IptvPlayer/{Current}");
            return h;
        }

        public static string FeedUrl =>
            Environment.GetEnvironmentVariable("IPTVPLAYER_UPDATE_URL") is { Length: > 0 } o ? o
                : $"https://api.github.com/repos/{Repo}/releases/latest";

        public static Version Current
        {
            get
            {
                var info = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
                var core = info.Split('+', '-')[0];
                return Version.TryParse(core, out var v) ? v : Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);
            }
        }

        /// <summary>Installed by the setup (has its uninstaller next to it) vs. a copied/portable folder.</summary>
        public static bool IsInstalled => File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe"));

        /// <summary>Latest published release (newer or not). Throws UpdateFeedException with a readable reason.</summary>
        public static async Task<UpdateInfo> GetLatestAsync(CancellationToken ct = default)
        {
            HttpResponseMessage resp;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, FeedUrl);
                req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
                resp = await Http.SendAsync(req, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                throw new UpdateFeedException("Can't reach the update server: " + ex.Message);
            }
            using (resp)
            {
                if ((int)resp.StatusCode == 404)
                    throw new UpdateFeedException("No public release found (the GitHub repository must be public for updates).");
                if (!resp.IsSuccessStatusCode)
                    throw new UpdateFeedException($"Update server answered HTTP {(int)resp.StatusCode}.");
                var j = JObject.Parse(await resp.Content.ReadAsStringAsync(ct));
                var tag = j["tag_name"]?.ToString() ?? "";
                if (!Version.TryParse(tag.TrimStart('v', 'V'), out var ver)) throw new UpdateFeedException($"Unrecognised release tag '{tag}'.");
                string? Url(Func<string, bool> pick, out string? name)
                {
                    var a = (j["assets"] as JArray)?.FirstOrDefault(x => pick(x["name"]?.ToString() ?? ""));
                    name = a?["name"]?.ToString();
                    return a?["browser_download_url"]?.ToString();
                }
                var setup = Url(n => n.StartsWith("IptvPlayer-Setup-", StringComparison.OrdinalIgnoreCase) && n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase), out var setupName);
                var zip = Url(n => n.EndsWith("-portable-win-x64.zip", StringComparison.OrdinalIgnoreCase), out var zipName);
                var sums = Url(n => n.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase), out _);
                return new UpdateInfo(ver, tag, setup, setupName, zip, zipName, sums, j["body"]?.ToString() ?? "", j["html_url"]?.ToString() ?? "");
            }
        }

        /// <summary>Downloads, verifies against SHA256SUMS.txt and starts the update. Returns once the app should exit.</summary>
        public static async Task InstallAsync(UpdateInfo u, IProgress<string> progress, CancellationToken ct = default)
        {
            bool installed = IsInstalled;
            var url = installed ? u.SetupUrl : u.ZipUrl;
            var name = installed ? u.SetupName : u.ZipName;
            if (url == null || name == null) throw new UpdateFeedException($"Release {u.Tag} has no {(installed ? "installer" : "portable zip")}.");
            if (u.SumsUrl == null) throw new UpdateFeedException($"Release {u.Tag} has no SHA256SUMS.txt; not installing an unverified file.");

            var dir = Path.Combine(Path.GetTempPath(), "IptvPlayer-update");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, name);

            using (var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();
                var total = resp.Content.Headers.ContentLength ?? 0;
                await using var src = await resp.Content.ReadAsStreamAsync(ct);
                await using var dst = File.Create(file);
                var buf = new byte[1 << 16];
                long done = 0; int n; var lastReport = 0L;
                while ((n = await src.ReadAsync(buf, ct)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n), ct);
                    done += n;
                    if (done - lastReport > 512 * 1024 || done == total)
                    {
                        lastReport = done;
                        progress.Report(total > 0 ? $"Downloading {done * 100 / total}%" : $"Downloading {done / 1048576} MB");
                    }
                }
            }

            progress.Report("Verifying");
            var sums = await Http.GetStringAsync(u.SumsUrl, ct);
            var expected = sums.Split('\n').Select(l => l.Trim().Split(new[] { ' ', '*' }, StringSplitOptions.RemoveEmptyEntries))
                .FirstOrDefault(p => p.Length >= 2 && p[^1].Equals(name, StringComparison.OrdinalIgnoreCase))?[0];
            string actual;
            await using (var fs = File.OpenRead(file)) actual = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
            if (expected == null || !expected.Equals(actual, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(file);
                throw new UpdateFeedException($"Downloaded {name} doesn't match SHA256SUMS.txt; update cancelled.");
            }
            Log.Write($"update {Current} -> {u.Version}: {name} verified ({actual[..12]}…), starting {(installed ? "installer" : "portable swap")}");

            progress.Report("Installing");
            if (installed)
            {
                // /RELAUNCH=1 makes the setup start the app again (with --after-update) when it's done.
                Process.Start(new ProcessStartInfo(file, "/SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /RELAUNCH=1") { UseShellExecute = true });
            }
            else
            {
                var stage = Path.Combine(dir, "portable-" + u.Version);
                if (Directory.Exists(stage)) Directory.Delete(stage, true);
                ZipFile.ExtractToDirectory(file, stage);
                var appDir = AppContext.BaseDirectory.TrimEnd('\\');
                var exe = Path.Combine(appDir, "IptvPlayer.exe");
                var script = Path.Combine(dir, "swap.ps1");
                File.WriteAllText(script,
                    "$ErrorActionPreference='Continue'\r\n" +
                    $"Wait-Process -Id {Environment.ProcessId} -Timeout 60 -ErrorAction SilentlyContinue\r\n" +
                    "Start-Sleep -Milliseconds 500\r\n" +
                    $"robocopy \"{stage}\" \"{appDir}\" /E /R:5 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null\r\n" +
                    $"Start-Process \"{exe}\" -ArgumentList '--after-update'\r\n");
                Process.Start(new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{script}\"")
                { UseShellExecute = false, CreateNoWindow = true });
            }
        }
    }
}
