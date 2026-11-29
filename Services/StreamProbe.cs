using System.Net;
using System.Net.Http;

namespace IptvPlayer.Services
{
    /// <summary>
    /// One quick request to learn why a stream failed (VLC itself only reports "error"/"ended").
    /// Used only after a failure: on a 1-connection line an extra request in the happy path would compete with VLC.
    /// </summary>
    public static class StreamProbe
    {
        private static readonly HttpClient Http = new(new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 6,
            ConnectTimeout = TimeSpan.FromSeconds(8),
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.Zero,
        })
        { Timeout = TimeSpan.FromSeconds(15) };

        /// <returns>status 0 = no HTTP answer (detail says why)</returns>
        public static async Task<(bool Ok, int Status, string Detail)> ProbeAsync(string url, CancellationToken ct = default)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("User-Agent", "VLC/3.0.21 LibVLC/3.0.21");
                req.Headers.TryAddWithoutValidation("Range", "bytes=0-0");
                req.Headers.ConnectionClose = true;
                using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                return (resp.IsSuccessStatusCode, (int)resp.StatusCode, resp.Content.Headers.ContentType?.MediaType ?? "");
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { return (false, 0, "timed out"); }
            catch (HttpRequestException ex) { return (false, 0, (ex.InnerException ?? ex).Message); }
            catch (Exception ex) { return (false, 0, ex.Message); }
        }
    }
}
