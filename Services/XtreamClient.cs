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
        public string BaseUrl { get; }
        public string Username { get; }
        public string Password { get; }

        public XtreamClient(string serverUrl, string username, string password)
        {
            BaseUrl = NormalizeUrl(serverUrl);
            Username = username;
            Password = password;
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (IptvPlayer)");
        }

        public HttpClient Http => _http;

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

        private string ApiUrl(string action, Dictionary<string, string>? extra = null)
        {
            var sb = new StringBuilder($"{BaseUrl}/player_api.php?username={Uri.EscapeDataString(Username)}&password={Uri.EscapeDataString(Password)}");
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
            var url = ApiUrl("");
            string resp;
            try
            {
                resp = await _http.GetStringAsync(url, ct);
            }
            catch (TaskCanceledException)
            {
                throw new XtreamAuthException("Connection timed out. Check the server URL/port.");
            }
            catch (HttpRequestException ex)
            {
                throw new XtreamAuthException($"Could not reach server: {ex.Message}");
            }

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
            return (userInfo["username"]?.ToString() ?? Username, $"status: {status}{expInfo}");
        }

        private async Task<List<T>> GetListAsync<T>(string action, Dictionary<string, string>? extra = null, CancellationToken ct = default)
        {
            var url = ApiUrl(action, extra);
            try
            {
                var resp = await _http.GetStringAsync(url, ct);
                if (string.IsNullOrWhiteSpace(resp)) return new List<T>();
                var token = JToken.Parse(resp);
                if (token.Type != JTokenType.Array) return new List<T>();
                return token.ToObject<List<T>>() ?? new List<T>();
            }
            catch
            {
                return new List<T>();
            }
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
