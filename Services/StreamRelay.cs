using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace IptvPlayer.Services
{
    public enum UpstreamState { Idle, Connecting, Streaming, Recovering }

    /// <summary>One version of a channel (e.g. "Main", "BK", "BK1") and the URLs it can be fetched from (one per server).</summary>
    public sealed record RelayFeed(string Label, string StreamId, IReadOnlyList<string> Urls);

    /// <summary>
    /// Local "cut-proof" relay for live MPEG-TS channels.
    ///
    /// VLC plays http://127.0.0.1:{port}/s/{id}.ts. The relay holds the real connection to the provider. When the
    /// provider stalls (no bytes for a few seconds) or drops the connection, the relay reconnects underneath, re-aligns
    /// on a 188-byte TS packet boundary and keeps feeding the *same* VLC connection. VLC never sees an error: it just
    /// plays out of its network cache, so a provider hiccup is invisible (or a short freeze on the last frame) instead
    /// of a black screen and a full restart.
    ///
    /// Reconnects always go back to the original URL, so the provider's load balancer can hand out a less busy edge
    /// server. After repeated failures it rotates through the backup servers configured for the line.
    /// </summary>
    public sealed class StreamRelay : IDisposable
    {
        private readonly object _gate = new();
        private readonly HttpClient _http;
        private readonly CancellationTokenSource _cts = new();
        private TcpListener? _listener;
        private int _port;
        private RelaySession? _session;

        public StreamRelay()
        {
            var handler = new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(6),
                AutomaticDecompression = DecompressionMethods.None,
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 6,
                PooledConnectionLifetime = TimeSpan.FromSeconds(30),
                PooledConnectionIdleTimeout = TimeSpan.FromSeconds(5),
            };
            _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        }

        public RelaySession? Current { get { lock (_gate) return _session; } }

        public RelaySession Start(IReadOnlyList<RelayFeed> feeds, string label, int playerBufferMs, bool autoSwitchFeeds)
        {
            EnsureListening();
            lock (_gate)
            {
                var prev = _session;
                prev?.Stop();
                // The new session waits for the previous upstream socket to close first: many lines allow only one
                // connection, and overlapping them gets "HTTP 403/509 max connections" from the provider.
                _session = new RelaySession(_http, feeds, label, _port, prev?.UpstreamTask, playerBufferMs) { AutoSwitchFeeds = autoSwitchFeeds };
                _session.Begin();
                return _session;
            }
        }

        public void Stop()
        {
            lock (_gate)
            {
                _session?.Stop();
                _session = null;
            }
        }

        private void EnsureListening()
        {
            if (_listener != null) return;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            _port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptLoopAsync(_cts.Token);
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener!.AcceptTcpClientAsync(ct); }
                catch { if (ct.IsCancellationRequested) return; await Task.Delay(50); continue; }
                _ = HandleClientAsync(client, ct);
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            {
                try
                {
                    client.NoDelay = true;
                    var ns = client.GetStream();
                    var path = await ReadRequestPathAsync(ns, ct);
                    RelaySession? s;
                    lock (_gate) s = _session;
                    if (path == null || s == null || !path.StartsWith($"/s/{s.Id}", StringComparison.Ordinal))
                    {
                        await WriteAsciiAsync(ns, "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", ct);
                        return;
                    }
                    await s.ServeAsync(ns);
                }
                catch { /* VLC went away */ }
            }
        }

        private static async Task<string?> ReadRequestPathAsync(NetworkStream ns, CancellationToken ct)
        {
            using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
            t.CancelAfter(5000);
            var buf = new byte[8192];
            int len = 0;
            try
            {
                while (len < buf.Length)
                {
                    int n = await ns.ReadAsync(buf.AsMemory(len), t.Token);
                    if (n == 0) return null;
                    len += n;
                    var text = Encoding.ASCII.GetString(buf, 0, len);
                    if (text.Contains("\r\n\r\n"))
                    {
                        var first = text.Split("\r\n")[0].Split(' ');
                        return first.Length >= 2 ? first[1] : null;
                    }
                }
            }
            catch { }
            return null;
        }

        internal static Task WriteAsciiAsync(Stream s, string text, CancellationToken ct) =>
            s.WriteAsync(Encoding.ASCII.GetBytes(text), ct).AsTask();

        public void Dispose()
        {
            Stop();
            _cts.Cancel();
            try { _listener?.Stop(); } catch { }
            _http.Dispose();
        }
    }

    public sealed class RelaySession
    {
        // Tuning. A live TS feed sends data continuously; 3.5 s of silence means the provider is choking.
        private static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan FirstByteTimeout = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan IdleNoClient = TimeSpan.FromSeconds(45);
        private const long StaleChunkMs = 4000;   // on a VLC re-attach, skip backlog older than this
        private const string UserAgent = "VLC/3.0.21 LibVLC/3.0.21";

        private readonly HttpClient _http;
        private readonly IReadOnlyList<RelayFeed> _feeds;
        private volatile int _feedIdx;
        private volatile int _pendingFeed = -1;
        private string _pendingReason = "";
        private readonly Queue<DateTime> _incidents = new();
        private DateTime _feedSwitchedUtc = DateTime.MinValue;   // no cool-down before the first switch
        private bool _streamedOnFeed;
        private bool _feedJustSwitched;
        private CancellationTokenSource? _connCts;
        private IReadOnlyList<string> _urls => _feeds[_feedIdx].Urls;
        private readonly int _port;
        private readonly Task? _previous;
        private readonly CancellationTokenSource _cts = new();
        // ~48 MB max. While VLC is attached a full queue back-pressures the provider (like VLC reading directly);
        // with no player attached the oldest chunks are dropped instead so the provider socket never stalls.
        private const int QueueCap = 768;
        private readonly Channel<Chunk> _ch = Channel.CreateBounded<Chunk>(new BoundedChannelOptions(QueueCap)
        {
            FullMode = BoundedChannelFullMode.Wait, SingleReader = false, SingleWriter = true
        });
        private CancellationTokenSource? _readCts;
        private CancellationTokenSource? _clientCts;
        private volatile string? _forcedReason;
        private DateTime _lastForcedUtc = DateTime.MinValue;
        private DateTime _noClientSinceUtc = DateTime.UtcNow;
        private long _upstreamBytes;
        private readonly double _lagLimitSec;
        private DateTime _lastSlowUtc = DateTime.MinValue;
        private DateTime _streamingSinceUtc = DateTime.UtcNow;

        public string Id { get; } = Guid.NewGuid().ToString("N")[..12];
        public string Label { get; }
        public string LocalUrl => $"http://127.0.0.1:{_port}/s/{Id}.ts";
        public Task UpstreamTask { get; private set; } = Task.CompletedTask;

        public volatile UpstreamState State = UpstreamState.Idle;
        public volatile bool ClientConnected;
        public volatile bool NotTransportStream;
        public volatile string CurrentHost = "";
        public volatile string LastIssue = "";
        public DateTime LastIssueAt { get; private set; }
        public int Recoveries { get; private set; }      // seamless re-connections after the stream had been flowing
        public int ConsecutiveFailures { get; private set; }
        public DateTime RecoveringSinceUtc { get; private set; }
        public long UpstreamBytes => Interlocked.Read(ref _upstreamBytes);
        public bool IsStopped => _cts.IsCancellationRequested;

        /// <summary>Switch to the next backup feed by itself when the current one keeps cutting or is down.</summary>
        public volatile bool AutoSwitchFeeds;
        public int FeedCount => _feeds.Count;
        public int FeedIndex => _feedIdx;
        public RelayFeed CurrentFeed => _feeds[_feedIdx];
        public int FeedSwitches { get; private set; }

        /// <summary>Raised (thread pool) after the relay moved to another feed: (session, from, to, reason).</summary>
        public event Action<RelaySession, RelayFeed, RelayFeed, string>? FeedChanged;

        /// <summary>Manually move to another feed (seamless: same stitching as a reconnect).</summary>
        public void SwitchFeed(int index, string reason)
        {
            if (_feeds.Count < 2 || index < 0 || index >= _feeds.Count || index == _feedIdx) return;
            _pendingReason = reason;
            _pendingFeed = index;
            try { _connCts?.Cancel(); } catch { }
        }

        /// <summary>Raised (thread pool) when the provider sends something the relay can't carry (HLS playlist etc.).</summary>
        public event Action<RelaySession>? NotTs;

        internal RelaySession(HttpClient http, IReadOnlyList<RelayFeed> feeds, string label, int port, Task? previous, int playerBufferMs)
        {
            // take a fresh connection once the provider has eaten ~40% of the player's buffer
            _lagLimitSec = Math.Clamp(playerBufferMs / 1000.0 * 0.4, 1.0, 2.5);
            _http = http;
            _feeds = feeds.Count > 0 && feeds.All(f => f.Urls.Count > 0) ? feeds : throw new ArgumentException("no upstream url");
            Label = label;
            _port = port;
            _previous = previous;
        }

        internal void Begin()
        {
            UpstreamTask = Task.Run(RunUpstreamAsync);
            _ = Task.Run(IdleWatchAsync);
        }

        public void Stop()
        {
            if (_cts.IsCancellationRequested) return;
            _cts.Cancel();
            _ch.Writer.TryComplete();
        }

        /// <summary>
        /// The player is starving although bytes still arrive (provider delivering slower than real time).
        /// Drop this connection and take a fresh one, which usually lands on a less loaded edge and starts with a burst.
        /// Rate-limited so it can't thrash.
        /// </summary>
        public bool RequestReconnect(string reason)
        {
            if (State != UpstreamState.Streaming) return false;
            // a connection that just started is still refilling the player; reconnecting again would only skip content
            if ((DateTime.UtcNow - _streamingSinceUtc).TotalSeconds < 10) return false;
            if ((DateTime.UtcNow - _lastForcedUtc).TotalSeconds < 20) return false;
            _lastForcedUtc = DateTime.UtcNow;
            _forcedReason = reason;
            try { _readCts?.Cancel(); } catch { }
            return true;
        }

        private async Task RunUpstreamAsync()
        {
            var ct = _cts.Token;
            if (_previous != null)
            {
                try { await Task.WhenAny(_previous, Task.Delay(1500, ct)); } catch { return; }
            }

            int idx = 0;
            bool everStreamed = false;
            var aligner = new TsAligner();
            var retimer = new TsRetimer();
            var buf = new byte[64 * 1024];

            while (!ct.IsCancellationRequested)
            {
                if (_pendingFeed >= 0)
                {
                    var target = _pendingFeed;
                    _pendingFeed = -1;
                    ApplyFeedSwitch(target, _pendingReason);
                    idx = 0;
                }
                if (idx >= _urls.Count) idx = 0;
                var url = _urls[idx];
                string host;
                try { host = new Uri(url).Authority; } catch { host = "?"; }
                CurrentHost = host;
                State = everStreamed ? UpstreamState.Recovering : UpstreamState.Connecting;

                string issue;
                int status = 0;
                long bytesThisConn = 0;
                bool forced = false;
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                    req.Headers.TryAddWithoutValidation("Accept", "*/*");
                    req.Headers.ConnectionClose = true;

                    using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    _connCts = connCts;
                    if (_pendingFeed >= 0) connCts.Cancel();
                    using var hdrCts = CancellationTokenSource.CreateLinkedTokenSource(connCts.Token);
                    hdrCts.CancelAfter(HeaderTimeout);
                    using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, hdrCts.Token);
                    if (!resp.IsSuccessStatusCode)
                    {
                        status = (int)resp.StatusCode;
                        throw new UpstreamIssue($"provider answered HTTP {status}");
                    }
                    var ctype = resp.Content.Headers.ContentType?.MediaType ?? "";
                    if (ctype.Contains("mpegurl", StringComparison.OrdinalIgnoreCase))
                    {
                        MarkNotTs($"content-type {ctype}");
                        return;
                    }

                    using var body = await resp.Content.ReadAsStreamAsync(connCts.Token);
                    aligner.Reset();
                    retimer.NewConnection();
                    while (true)
                    {
                        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(connCts.Token);
                        _readCts = readCts;
                        readCts.CancelAfter(bytesThisConn > 0 ? StallTimeout : FirstByteTimeout);
                        int n;
                        try { n = await body.ReadAsync(buf, readCts.Token); }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            if (_pendingFeed >= 0) { forced = true; throw new FeedSwitchRequested(); }
                            var fr = _forcedReason;
                            _forcedReason = null;
                            if (fr != null) { forced = true; throw new UpstreamIssue(fr); }
                            throw new UpstreamIssue(bytesThisConn > 0
                                ? $"no data for {StallTimeout.TotalSeconds:0.#} s (provider stalled)"
                                : "connected but provider sent nothing");
                        }
                        if (n == 0) throw new UpstreamIssue("provider closed the connection");

                        bytesThisConn += n;
                        Interlocked.Add(ref _upstreamBytes, n);

                        var aligned = aligner.Push(buf.AsSpan(0, n));
                        if (aligned == null)
                        {
                            if (!aligner.Synced && bytesThisConn > 512 * 1024) { MarkNotTs("no MPEG-TS sync in first 512 KB"); return; }
                            if (bytesThisConn <= 4096 && LooksLikePlaylist(buf, n)) { MarkNotTs("HLS playlist body"); return; }
                            continue;
                        }

                        var outData = retimer.Process(aligned, Environment.TickCount64);
                        if (outData == null) continue;   // holding the start of a new connection until its first PCR
                        var chunk = new Chunk(Environment.TickCount64, outData);
                        while (!_ch.Writer.TryWrite(chunk))
                        {
                            if (!ClientConnected) { _ch.Reader.TryRead(out _); continue; }
                            retimer.PausePacing();
                            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            waitCts.CancelAfter(1000);   // re-check ClientConnected every second
                            try { await _ch.Writer.WaitToWriteAsync(waitCts.Token); }
                            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                        }

                        if (State != UpstreamState.Streaming)
                        {
                            if (_feedJustSwitched)
                            {
                                _feedJustSwitched = false;
                                Log.Write($"[{Label}] streaming {CurrentFeed.Label} ({CurrentFeed.StreamId}) {(DateTime.UtcNow - _feedSwitchedUtc).TotalSeconds:0.0} s after the switch");
                            }
                            else if (everStreamed)
                            {
                                Recoveries++;
                                Log.Write($"[{Label}] recovered on {host} after {(DateTime.UtcNow - RecoveringSinceUtc).TotalSeconds:0.0} s (recovery #{Recoveries})");
                            }
                            else Log.Write($"[{Label}] streaming from {host}");
                            State = UpstreamState.Streaming;
                            _streamingSinceUtc = DateTime.UtcNow;
                            everStreamed = true;
                            _streamedOnFeed = true;
                        }
                        if (ConsecutiveFailures > 0 && bytesThisConn > 512 * 1024) ConsecutiveFailures = 0;

                        if (retimer.LagSeconds > _lagLimitSec && (DateTime.UtcNow - _lastSlowUtc).TotalSeconds > 15)
                        {
                            // a slow edge tends to stay slow: if this keeps happening, move to the next server
                            if (_urls.Count > 1 && (DateTime.UtcNow - _lastSlowUtc).TotalSeconds < 90) idx = (idx + 1) % _urls.Count;
                            _lastSlowUtc = DateTime.UtcNow;
                            forced = true;
                            throw new UpstreamIssue($"provider fell {retimer.LagSeconds:0.0} s behind real time (slow delivery)");
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (FeedSwitchRequested) { continue; }
                catch (OperationCanceledException) when (_pendingFeed >= 0) { continue; }
                catch (UpstreamIssue ex) { issue = ex.Message; }
                catch (OperationCanceledException) { issue = "provider did not answer in time"; }
                catch (HttpRequestException ex) { issue = "network: " + Short(ex); }
                catch (IOException ex) { issue = "connection dropped: " + Short(ex); }
                catch (Exception ex) { issue = ex.GetType().Name + ": " + ex.Message; }
                finally { _readCts = null; _connCts = null; }

                if (ct.IsCancellationRequested) break;

                if (State == UpstreamState.Streaming || !everStreamed) RecoveringSinceUtc = DateTime.UtcNow;
                if (everStreamed) State = UpstreamState.Recovering;
                ConsecutiveFailures++;
                LastIssue = issue;
                LastIssueAt = DateTime.Now;
                Log.Write($"[{Label}] cut: {issue} · {CurrentFeed.Label} on {host} · {bytesThisConn / 1024:N0} KB on this connection · attempt {ConsecutiveFailures}");

                // backup feeds: leave a feed that is down or keeps cutting
                var now = DateTime.UtcNow;
                _incidents.Enqueue(now);
                while (_incidents.Count > 0 && (now - _incidents.Peek()).TotalSeconds > 120) _incidents.Dequeue();
                if (AutoSwitchFeeds && _feeds.Count > 1)
                {
                    var sinceSwitch = (now - _feedSwitchedUtc).TotalSeconds;
                    string? why = null;
                    if (!_streamedOnFeed && ConsecutiveFailures >= 3) why = $"{CurrentFeed.Label} not answering ({issue})";
                    else if (ConsecutiveFailures >= 4 && sinceSwitch > 20) why = $"{CurrentFeed.Label} down for {(now - RecoveringSinceUtc).TotalSeconds:0} s";
                    else if (_incidents.Count >= 3 && sinceSwitch > 45) why = $"{CurrentFeed.Label} cut {_incidents.Count} times in 2 min";
                    if (why != null)
                    {
                        ApplyFeedSwitch((_feedIdx + 1) % _feeds.Count, why);
                        idx = 0;
                        continue;   // connect to the new feed immediately
                    }
                }

                // after two failures in a row on one server, try the next one (if the line has backups)
                if (!forced && _urls.Count > 1 && ConsecutiveFailures % 2 == 0) idx = (idx + 1) % _urls.Count;

                // first retry is immediate: most cuts are a single dropped connection
                int delay = forced ? 0 : ConsecutiveFailures switch { 1 => 0, 2 => 400, 3 => 1000, 4 => 2000, 5 => 3000, _ => 5000 };
                // "max connections" / overload answers: give the provider time to release our previous socket
                if (status is 403 or 406 or 429 or 456 or 458 or 503 or 509 or 551) delay = Math.Max(delay, 1500);
                // wait, but wake up at once for a manual feed switch
                for (int waited = 0; waited < delay && _pendingFeed < 0; waited += 100)
                {
                    try { await Task.Delay(100, ct); } catch { break; }
                }
            }
            State = UpstreamState.Idle;
        }

        private void ApplyFeedSwitch(int target, string reason)
        {
            var from = CurrentFeed;
            _feedIdx = target;
            _incidents.Clear();
            _feedSwitchedUtc = DateTime.UtcNow;
            _streamedOnFeed = false;
            _feedJustSwitched = true;
            RecoveringSinceUtc = DateTime.UtcNow;
            ConsecutiveFailures = 0;
            FeedSwitches++;
            var to = CurrentFeed;
            Log.Write($"[{Label}] feed switch {from.Label} -> {to.Label}: {reason}");
            var h = FeedChanged;
            if (h != null) _ = Task.Run(() => { try { h(this, from, to, reason); } catch { } });
        }

        private async Task IdleWatchAsync()
        {
            var ct = _cts.Token;
            while (!ct.IsCancellationRequested)
            {
                try { await Task.Delay(5000, ct); } catch { return; }
                if (!ClientConnected && DateTime.UtcNow - _noClientSinceUtc > IdleNoClient)
                {
                    Log.Write($"[{Label}] no player attached for {IdleNoClient.TotalSeconds:0} s, closing provider connection");
                    Stop();
                }
            }
        }

        internal async Task ServeAsync(NetworkStream ns)
        {
            var mine = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            var old = Interlocked.Exchange(ref _clientCts, mine);
            try { old?.Cancel(); } catch { }
            ClientConnected = true;
            try
            {
                await RelayWriteHeaders(ns, mine.Token);
                long freshFrom = Environment.TickCount64 - StaleChunkMs;
                bool skipping = true;
                var reader = _ch.Reader;
                while (await reader.WaitToReadAsync(mine.Token))
                {
                    while (reader.TryRead(out var c))
                    {
                        if (skipping && c.Ticks < freshFrom) continue;
                        skipping = false;
                        await ns.WriteAsync(c.Data, mine.Token);
                    }
                }
            }
            catch { /* player closed or session stopped */ }
            finally
            {
                if (ReferenceEquals(Volatile.Read(ref _clientCts), mine))
                {
                    ClientConnected = false;
                    _noClientSinceUtc = DateTime.UtcNow;
                }
                mine.Dispose();
            }
        }

        private static Task RelayWriteHeaders(NetworkStream ns, CancellationToken ct) =>
            StreamRelay.WriteAsciiAsync(ns, "HTTP/1.1 200 OK\r\nContent-Type: video/mp2t\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n", ct);

        private void MarkNotTs(string why)
        {
            NotTransportStream = true;
            Log.Write($"[{Label}] not an MPEG-TS stream ({why}); handing it to VLC directly");
            Stop();
            try { NotTs?.Invoke(this); } catch { }
        }

        private static bool LooksLikePlaylist(byte[] b, int n) =>
            n >= 7 && Encoding.ASCII.GetString(b, 0, Math.Min(n, 16)).TrimStart('﻿', ' ', '\r', '\n').StartsWith("#EXTM3U", StringComparison.Ordinal);

        private static string Short(Exception ex)
        {
            var e = ex;
            while (e.InnerException != null) e = e.InnerException;
            return e.Message;
        }

        private readonly record struct Chunk(long Ticks, byte[] Data);
        private sealed class UpstreamIssue : Exception { public UpstreamIssue(string m) : base(m) { } }
        private sealed class FeedSwitchRequested : Exception { }
    }

    /// <summary>
    /// Makes provider reconnects invisible to VLC's clock and measures delivery speed.
    ///
    /// A reconnect joins the provider at its live point, usually a few seconds ahead of where VLC is playing. With raw
    /// timestamps VLC sees the clock jump and freezes on the last frame until it catches up. The retimer shifts every
    /// PCR/PTS/DTS of the new connection so its first PCR lands one frame after the last PCR of the previous connection:
    /// VLC sees one continuous stream (with a small content skip) and keeps playing from its buffer.
    ///
    /// The same PCRs tell how fast the provider delivers relative to real time. <see cref="LagSeconds"/> grows when the
    /// provider is slower than real time; the session takes a fresh connection before the player's buffer runs dry.
    /// </summary>
    internal sealed class TsRetimer
    {
        private const int P = 188;
        private const long Wrap = 1L << 33;     // PCR base / PTS / DTS are 33-bit, 90 kHz
        private const long AnchorGap = 3600;    // 40 ms
        private const int MaxHold = 2 * 1024 * 1024;

        private long _offset;
        private bool _needAnchor, _haveLast;
        private long _lastPcrOut;
        private int _pcrPid = -1;
        private readonly List<byte[]> _held = new();
        private int _heldBytes;
        private long _lastPcrIn = -1, _lastWallMs;
        // keyframe gate: after a reconnect, skip video until the next random-access point so the decoder doesn't
        // freeze on frames that reference pictures we never received
        private int _videoPid = -1;
        private bool _videoRai;          // this stream marks keyframes with random_access_indicator
        private bool _waitKey;
        private long _gateStartMs;
        private const long MaxGateMs = 3000;

        public double LagSeconds { get; private set; }
        public bool Shifting => _offset != 0;

        public void NewConnection()
        {
            _needAnchor = _haveLast;
            _waitKey = _haveLast && _videoRai && _videoPid >= 0;
            _gateStartMs = -1;
            _held.Clear();
            _heldBytes = 0;
            _pcrPid = -1;
            _lastPcrIn = -1;
            LagSeconds = 0;
        }

        /// <summary>We stopped reading on purpose (player not consuming): don't count that as provider slowness.</summary>
        public void PausePacing() => _lastPcrIn = -1;

        /// <summary>Rewrites in place. Returns bytes to forward, or null while holding the start of a new connection until its first PCR.</summary>
        public byte[]? Process(byte[] data, long nowMs)
        {
            if (_waitKey)
            {
                if (_gateStartMs < 0) _gateStartMs = nowMs;
                int k = FindKeyframe(data);
                if (k < 0)
                {
                    if (nowMs - _gateStartMs < MaxGateMs) return null;
                    _waitKey = false;                      // no keyframe in time: forward anyway
                }
                else
                {
                    _waitKey = false;
                    if (k > 0) data = data.AsSpan(k).ToArray();
                }
            }
            if (_needAnchor)
            {
                _held.Add(data);
                _heldBytes += data.Length;
                if (FindPcr(data, out var pcrIn))
                {
                    _offset = Mod(_lastPcrOut + AnchorGap - pcrIn);
                    _needAnchor = false;
                }
                else if (_heldBytes < MaxHold) return null;
                else _needAnchor = false;   // no PCR at all: forward with the previous offset
                var all = _held.Count == 1 ? _held[0] : Concat(_held, _heldBytes);
                _held.Clear();
                _heldBytes = 0;
                Rewrite(all, nowMs);
                return all;
            }
            Rewrite(data, nowMs);
            return data;
        }

        private int FindKeyframe(byte[] d)
        {
            for (int o = 0; o + P <= d.Length; o += P)
            {
                if (d[o] != 0x47 || (d[o + 1] & 0x40) == 0 || ((d[o + 3] >> 4) & 2) == 0) continue;
                if ((((d[o + 1] & 0x1F) << 8) | d[o + 2]) != _videoPid) continue;
                if (d[o + 4] >= 1 && (d[o + 5] & 0x40) != 0) return o;
            }
            return -1;
        }

        private bool FindPcr(byte[] d, out long pcr)
        {
            for (int o = 0; o + P <= d.Length; o += P)
            {
                if (d[o] != 0x47 || ((d[o + 3] >> 4) & 2) == 0) continue;
                int alen = d[o + 4];
                if (alen < 7 || alen > 183 || (d[o + 5] & 0x10) == 0) continue;
                int pid = ((d[o + 1] & 0x1F) << 8) | d[o + 2];
                if (_pcrPid >= 0 && pid != _pcrPid) continue;
                _pcrPid = pid;
                pcr = ReadPcr(d, o + 6);
                return true;
            }
            pcr = 0;
            return false;
        }

        private void Rewrite(byte[] d, long nowMs)
        {
            for (int o = 0; o + P <= d.Length; o += P)
            {
                if (d[o] != 0x47) continue;
                int pid = ((d[o + 1] & 0x1F) << 8) | d[o + 2];
                bool pusi = (d[o + 1] & 0x40) != 0;
                int afc = (d[o + 3] >> 4) & 3;
                int payload = o + 4;
                if ((afc & 2) != 0)
                {
                    int alen = d[o + 4];
                    if (alen > 183) continue;
                    if (alen >= 1 && pusi && pid == _videoPid && (d[o + 5] & 0x40) != 0) _videoRai = true;
                    if (alen >= 7 && (d[o + 5] & 0x10) != 0)
                    {
                        long pcr = ReadPcr(d, o + 6);
                        if (_pcrPid < 0) _pcrPid = pid;
                        long outPcr = Mod(pcr + _offset);
                        if (pid == _pcrPid)
                        {
                            Pace(pcr, nowMs);
                            _lastPcrOut = outPcr;
                            _haveLast = true;
                        }
                        if (_offset != 0) WritePcr(d, o + 6, outPcr);
                    }
                    payload = o + 5 + alen;
                }
                if (!pusi || (afc & 1) == 0 || payload + 14 > o + P) continue;
                if (d[payload] != 0 || d[payload + 1] != 0 || d[payload + 2] != 1) continue;
                byte sid = d[payload + 3];
                if (_videoPid < 0 && sid >= 0xE0 && sid <= 0xEF) _videoPid = pid;
                if (_offset == 0) continue;
                if (sid is 0xBC or 0xBE or 0xBF or 0xF0 or 0xF1 or 0xF2 or 0xF8 or 0xFF) continue;
                if ((d[payload + 6] & 0xC0) != 0x80) continue;     // no MPEG-2 PES optional header
                int flags = d[payload + 7] >> 6;
                if ((flags & 2) != 0) WriteTs(d, payload + 9, Mod(ReadTs(d, payload + 9) + _offset));
                if (flags == 3 && payload + 19 <= o + P) WriteTs(d, payload + 14, Mod(ReadTs(d, payload + 14) + _offset));
            }
        }

        private void Pace(long pcr, long nowMs)
        {
            if (_lastPcrIn >= 0)
            {
                double dp = Mod(pcr - _lastPcrIn) / 90000.0;
                double dw = (nowMs - _lastWallMs) / 1000.0;
                if (dp < 5) LagSeconds = Math.Max(0, LagSeconds + dw - dp);   // bigger jump = source discontinuity
            }
            _lastPcrIn = pcr;
            _lastWallMs = nowMs;
        }

        private static long Mod(long v) => ((v % Wrap) + Wrap) % Wrap;

        private static long ReadPcr(byte[] b, int i) =>
            ((long)b[i] << 25) | ((long)b[i + 1] << 17) | ((long)b[i + 2] << 9) | ((long)b[i + 3] << 1) | ((long)b[i + 4] >> 7);

        private static void WritePcr(byte[] b, int i, long v)
        {
            b[i] = (byte)(v >> 25);
            b[i + 1] = (byte)(v >> 17);
            b[i + 2] = (byte)(v >> 9);
            b[i + 3] = (byte)(v >> 1);
            b[i + 4] = (byte)(((v & 1) << 7) | (b[i + 4] & 0x7F));   // keep reserved bits + extension high bit
        }

        private static long ReadTs(byte[] b, int i) =>
            (((long)(b[i] >> 1) & 0x07) << 30) | ((long)b[i + 1] << 22) | (((long)b[i + 2] >> 1) << 15) | ((long)b[i + 3] << 7) | ((long)b[i + 4] >> 1);

        private static void WriteTs(byte[] b, int i, long v)
        {
            b[i] = (byte)((b[i] & 0xF0) | (int)(((v >> 30) & 0x07) << 1) | 1);
            b[i + 1] = (byte)(v >> 22);
            b[i + 2] = (byte)((((v >> 15) & 0x7F) << 1) | 1);
            b[i + 3] = (byte)(v >> 7);
            b[i + 4] = (byte)(((v & 0x7F) << 1) | 1);
        }

        private static byte[] Concat(List<byte[]> parts, int total)
        {
            var r = new byte[total];
            int o = 0;
            foreach (var p in parts) { Buffer.BlockCopy(p, 0, r, o, p.Length); o += p.Length; }
            return r;
        }
    }

    /// <summary>
    /// Re-frames an arbitrary byte stream into whole 188-byte MPEG-TS packets. Each new provider connection starts
    /// unsynced, so a partial packet from a cut connection is never glued to the start of the next one.
    /// </summary>
    internal sealed class TsAligner
    {
        private const int P = 188;
        private const byte Sync = 0x47;
        private readonly byte[] _carry = new byte[P * 4];
        private int _carryLen;

        public bool Synced { get; private set; }

        public void Reset() { _carryLen = 0; Synced = false; }

        public byte[]? Push(ReadOnlySpan<byte> data)
        {
            var work = new byte[_carryLen + data.Length];
            Buffer.BlockCopy(_carry, 0, work, 0, _carryLen);
            data.CopyTo(work.AsSpan(_carryLen));
            int len = work.Length, off = 0, outLen = 0;
            var output = new byte[len];

            while (true)
            {
                if (!Synced)
                {
                    int s = FindSync(work, off, len);
                    if (s < 0) { off = Math.Max(off, len - 2 * P); break; }
                    off = s;
                    Synced = true;
                }
                if (off + P > len) break;
                if (work[off] != Sync) { Synced = false; continue; }
                Buffer.BlockCopy(work, off, output, outLen, P);
                outLen += P;
                off += P;
            }

            _carryLen = len - off;
            if (_carryLen > _carry.Length) { off = len - _carry.Length; _carryLen = _carry.Length; }
            Buffer.BlockCopy(work, off, _carry, 0, _carryLen);

            if (outLen == 0) return null;
            if (outLen != output.Length) Array.Resize(ref output, outLen);
            return output;
        }

        // Three sync bytes 188 apart = confidently aligned.
        private static int FindSync(byte[] b, int from, int len)
        {
            for (int i = from; i + 2 * P < len; i++)
                if (b[i] == Sync && b[i + P] == Sync && b[i + 2 * P] == Sync) return i;
            return -1;
        }
    }
}
