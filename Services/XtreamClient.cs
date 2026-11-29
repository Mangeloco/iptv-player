using System.Net;
using System.Net.Http;
using System.Text;
using IptvPlayer.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace IptvPlayer.Services
{
    public class XtreamAuthException : Exception
    {
        public XtreamAuthException(string message) : base(message) { }
    }

    public class XtreamClient
    {
        private readonly HttpClient _http;
        private readonly List<string> _servers = new();
        public string BaseUrl { get; private set; }
        public string Username { get; }
        public string Password { get; }

        /// <summary>Main server first, then backups. Live playback rotates through these when one keeps cutting.</summary>
        public IReadOnlyList<string> Servers => _servers;

        /// <summary>max_connections reported by the panel (0 = unknown).</summary>
        public int MaxConnections { get; private set; }

        public XtreamClient(string serverUrl, string username, string password, IEnumerable<string>? backupServers = null)
        {
            BaseUrl = NormalizeUrl(serverUrl);
            Username = username;
            Password = password;
            _servers.Add(BaseUrl);
            foreach (var b in backupServers ?? Enumerable.Empty<string>()) AddServer(b);
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (IptvPlayer)");
        }

        public HttpClient Http => _http;

        private void AddServer(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return;
            var n = NormalizeUrl(url);
            if (!_servers.Any(s => string.Equals(s, n, StringComparison.OrdinalIgnoreCase))) _servers.Add(n);
        }

        /// <summary>Splits a free-text list of backup URLs (commas, semicolons, spaces or new lines).</summary>
        public static List<string> ParseServerList(string? text) =>
            (text ?? "").Split(new[] { ',', ';', ' ', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(t => t.Trim()).Where(t => t.Length > 0).ToList();

        private static string NormalizeUrl(string input)
        {
            input = input.Trim().TrimEnd('/');
            if (!input.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !input.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                input = "http://" + input;
            }
            return input;
        }

        private string ApiUrl(string action, Dictionary<string, string>? extra = null, string? server = null)
        {
            var sb = new StringBuilder($"{server ?? BaseUrl}/player_api.php?username={Uri.EscapeDataString(Username)}&password={Uri.EscapeDataString(Password)}");
            if (!string.IsNullOrEmpty(action)) sb.Append($"&action={action}");
            if (extra != null)
            {
                foreach (var kv in extra)
                    sb.Append($"&{kv.Key}={Uri.EscapeDataString(kv.Value)}");
            }
            return sb.ToString();
        }

        public async Task<(string username, string serverInfo)> AuthenticateAsync(CancellationToken ct = default)
        {
            // Under heavy load the panel API times out too: try each server up to twice before giving up.
            string? resp = null;
            string lastError = "";
            foreach (var server in _servers.ToList())
            {
                for (int attempt = 1; attempt <= 2 && resp == null; attempt++)
                {
                    try
                    {
                        resp = await _http.GetStringAsync(ApiUrl("", null, server), ct);
                        if (!string.Equals(server, BaseUrl, StringComparison.OrdinalIgnoreCase))
                        {
                            Log.Write($"main server unreachable, using backup {new Uri(server).Authority}");
                            BaseUrl = server;
                            _servers.Remove(server);
                            _servers.Insert(0, server);
                        }
                    }
                    catch (TaskCanceledException) when (!ct.IsCancellationRequested) { lastError = "Connection timed out. Check the server URL/port."; }
                    catch (HttpRequestException ex) { lastError = $"Could not reach server: {ex.Message}"; }
                    if (resp == null && attempt == 1) await Task.Delay(800, ct);
                }
                if (resp != null) break;
            }
            if (resp == null) throw new XtreamAuthException(lastError);

            JObject obj;
            try { obj = JObject.Parse(resp); }
            catch { throw new XtreamAuthException("Server did not return a valid response (wrong URL?)."); }

            var userInfo = obj["user_info"];
            if (userInfo == null)
                throw new XtreamAuthException("Unexpected response from server (not an Xtream Codes panel?).");

            var auth = userInfo["auth"]?.ToString();
            if (auth != "1")
            {
                var msg = userInfo["message"]?.ToString();
                throw new XtreamAuthException(string.IsNullOrWhiteSpace(msg) ? "Authentication failed - check username/password." : msg);
            }

            var status = userInfo["status"]?.ToString() ?? "";
            var expDateRaw = userInfo["exp_date"]?.ToString();
            string expInfo = "";
            if (!string.IsNullOrEmpty(expDateRaw) && long.TryParse(expDateRaw, out var unix))
            {
                var exp = DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime();
                expInfo = $" · expires {exp:yyyy-MM-dd}";
            }
            MaxConnections = int.TryParse(userInfo["max_connections"]?.ToString(), out var mc) ? mc : 0;
            var consInfo = MaxConnections > 0 ? $" · {MaxConnections} connection{(MaxConnections == 1 ? "" : "s")}" : "";
            return (userInfo["username"]?.ToString() ?? Username, $"status: {status}{expInfo}{consInfo}");
        }

        private async Task<List<T>> GetListAsync<T>(string action, Dictionary<string, string>? extra = null, CancellationToken ct = default)
        {
            var url = ApiUrl(action, extra);
            // A loaded panel often fails one request and answers the next: 3 tries before showing an empty list.
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    var resp = await _http.GetStringAsync(url, ct);
                    if (string.IsNullOrWhiteSpace(resp)) return new List<T>();
                    var token = JToken.Parse(resp);
                    if (token.Type != JTokenType.Array) return new List<T>();
                    return token.ToObject<List<T>>() ?? new List<T>();
                }
                catch (Exception ex) when ((ex is HttpRequestException || ex is TaskCanceledException) && !ct.IsCancellationRequested)
                {
                    Log.Write($"api {action} failed (attempt {attempt}/3): {ex.Message}");
                    if (attempt < 3) await Task.Delay(1000 * attempt, ct);
                }
                catch
                {
                    return new List<T>();
                }
            }
            return new List<T>();
        }

        public Task<List<Category>> GetLiveCategoriesAsync(CancellationToken ct = default) => GetListAsync<Category>("get_live_categories", null, ct);
        public Task<List<Category>> GetVodCategoriesAsync(CancellationToken ct = default) => GetListAsync<Category>("get_vod_categories", null, ct);
        public Task<List<Category>> GetSeriesCategoriesAsync(CancellationToken ct = default) => GetListAsync<Category>("get_series_categories", null, ct);

        public Task<List<LiveChannel>> GetLiveStreamsAsync(string? categoryId = null, CancellationToken ct = default)
        {
            var extra = categoryId != null ? new Dictionary<string, string> { { "category_id", categoryId } } : null;
            return GetListAsync<LiveChannel>("get_live_streams", extra, ct);
        }

        public Task<List<VodStream>> GetVodStreamsAsync(string? categoryId = null, CancellationToken ct = default)
        {
            var extra = categoryId != null ? new Dictionary<string, string> { { "category_id", categoryId } } : null;
            return GetListAsync<VodStream>("get_vod_streams", extra, ct);
        }

        public Task<List<SeriesItem>> GetSeriesAsync(string? categoryId = null, CancellationToken ct = default)
        {
            var extra = categoryId != null ? new Dictionary<string, string> { { "category_id", categoryId } } : null;
            return GetListAsync<SeriesItem>("get_series", extra, ct);
        }

        public async Task<SeriesInfo?> GetSeriesInfoAsync(string seriesId, CancellationToken ct = default)
        {
            var url = ApiUrl("get_series_info", new Dictionary<string, string> { { "series_id", seriesId } });
            try
            {
                var resp = await _http.GetStringAsync(url, ct);
                return JsonConvert.DeserializeObject<SeriesInfo>(resp);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>(active, max) connections from the panel; nulls when it can't tell. Used to explain refusals.</summary>
        public async Task<(int? active, int? max)> GetConnectionsAsync(CancellationToken ct = default)
        {
            try
            {
                var u = JObject.Parse(await _http.GetStringAsync(ApiUrl(""), ct))["user_info"];
                return (int.TryParse(u?["active_cons"]?.ToString(), out var a) ? a : null,
                        int.TryParse(u?["max_connections"]?.ToString(), out var m) ? m : null);
            }
            catch { return (null, null); }
        }

        /// <summary>Same channel on every known server, current one first.</summary>
        public List<string> LiveStreamUrls(string streamId, string ext = "ts") =>
            _servers.Select(b => $"{b}/live/{Uri.EscapeDataString(Username)}/{Uri.EscapeDataString(Password)}/{streamId}.{ext}").ToList();

        public string LiveStreamUrl(string streamId, string ext = "ts") =>
            $"{BaseUrl}/live/{Uri.EscapeDataString(Username)}/{Uri.EscapeDataString(Password)}/{streamId}.{ext}";

        public string VodStreamUrl(string streamId, string ext) =>
            $"{BaseUrl}/movie/{Uri.EscapeDataString(Username)}/{Uri.EscapeDataString(Password)}/{streamId}.{ext}";

        public string SeriesStreamUrl(string episodeId, string ext) =>
            $"{BaseUrl}/series/{Uri.EscapeDataString(Username)}/{Uri.EscapeDataString(Password)}/{episodeId}.{ext}";

        public string XmltvUrl() =>
            $"{BaseUrl}/xmltv.php?username={Uri.EscapeDataString(Username)}&password={Uri.EscapeDataString(Password)}";
    }
}
