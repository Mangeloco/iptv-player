using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using IptvPlayer.Models;
using IptvPlayer.Services;
using LibVLCSharp.Shared;
using MediaPlayer = LibVLCSharp.Shared.MediaPlayer;
using Brush = System.Windows.Media.Brush;

namespace IptvPlayer
{
    public partial class MainWindow : Window
    {
        // ---- core ----
        private XtreamClient? _client;
        private readonly EpgService _epg = new();
        private LibVLC? _libVlc;
        private MediaPlayer? _mediaPlayer;
        private Media? _currentMedia;
        private string? _currentUrl;
        private AppSettings _settings = SettingsStore.Load();

        // ---- browse state ----
        private ItemKind _currentTab = ItemKind.Live;
        private List<Category> _categories = new();
        private List<BrowseItem> _allItems = new();
        private readonly ObservableCollection<BrowseItem> _displayed = new();
        private BrowseItem? _nowPlayingItem;
        private bool _restorePending;

        // ---- timers ----
        private readonly DispatcherTimer _epgTickTimer = new() { Interval = TimeSpan.FromSeconds(20) };
        private readonly DispatcherTimer _statsTimer = new() { Interval = TimeSpan.FromSeconds(1) };
        private readonly DispatcherTimer _osdTimer = new() { Interval = TimeSpan.FromSeconds(4) };
        private readonly DispatcherTimer _pointerTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
        private readonly DispatcherTimer _fsHideTimer = new() { Interval = TimeSpan.FromSeconds(3) };
        private readonly DispatcherTimer _hintTimer = new() { Interval = TimeSpan.FromSeconds(5) };
        private readonly DispatcherTimer _reconnectTimer = new() { Interval = TimeSpan.FromSeconds(2) };

        // ---- input ----
        private KeyboardHook? _hook;
        private bool _dialogOpen;
        private bool _syncingVolume;
        private Native.POINT _lastCursor;

        // ---- stats ----
        private long _lastReadBytes;
        private long _channelBytes;
        private long _sessionBytes;
        private long _lastNicBytes;
        private int _lastLostPictures;
        private int _lostRecently;
        private readonly Stopwatch _playClock = new();
        private readonly Stopwatch _tickClock = new();
        private float _bufferCache = 100;
        private DateTime _lastBufferEventUtc = DateTime.MinValue;
        private volatile string _pingText = "—";
        private CancellationTokenSource? _pingCts;
        private bool _streamErrored;
        private int _reconnectAttempts;

        // ---- resilience ----
        private readonly StreamRelay _relay = new();
        private RelaySession? _session;
        private bool _directFallback;            // this channel isn't MPEG-TS (e.g. HLS) -> VLC talks to the provider itself
        private bool _hasPlayed;                 // a frame/audio buffer was rendered since the last (re)start (VLC's "Playing" fires before its cache is filled)
        private DateTime _lastProgressUtc;       // last time a video frame or audio buffer was rendered
        private int _lastDisplayed, _lastAudioPlayed;
        private DateTime? _bufferingSinceUtc;
        private DateTime _mediaStartedUtc;       // last time VLC was (re)started; its cache refill is not a provider problem
        private int _watchdogStrikes;
        private int _channelRecoveries;          // seamless provider reconnects on sessions already replaced
        private int _playerRestarts;             // times the watchdog had to restart VLC on this channel
        private long _lastVodTimeMs, _vodLengthMs, _resumeAtMs;
        private static readonly int[] BufferSteps = { 2000, 5000, 8000, 12000, 20000 };

        // ---- backup feeds / VOD / updates ----
        private List<LiveChannel> _allLive = new();      // whole live list, to find a channel's [BK]/[BK1] copies
        private int _playGen;                            // bumps on every play/stop: stale async continuations bail out
        private int _vodFailStreak;
        private Media? _droppedMedia;
        private Media? _diagMedia;   // video size diagnostics logged once per media
        private long _vodProgressAnchorMs;
        private UpdateInfo? _pendingUpdate;
        private bool _updateBusy;
        private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(7) };
        private readonly bool _afterUpdate = Environment.GetCommandLineArgs().Any(a => a.Equals("--after-update", StringComparison.OrdinalIgnoreCase));
        private sealed record LiveRef(string Id, string Name, string Ext);

        // ---- scrub bar (movies / episodes) ----
        private bool _seekDragging, _seekUpdating;
        private DateTime _lastSeekUtc = DateTime.MinValue;

        // ---- fullscreen ----
        private bool _isFullscreen;
        private WindowState _prevState;
        private GridLength[] _savedCols = Array.Empty<GridLength>();

        public MainWindow()
        {
            InitializeComponent();
            ChannelList.ItemsSource = _displayed;

            _epgTickTimer.Tick += (_, _) => RefreshDisplayedEpgLabels();
            _statsTimer.Tick += (_, _) => StatsTick();
            _osdTimer.Tick += (_, _) => { _osdTimer.Stop(); FadeOutOsd(); };
            _pointerTimer.Tick += (_, _) => PointerTick();
            _fsHideTimer.Tick += (_, _) => HideFsControls();
            _hintTimer.Tick += (_, _) => { _hintTimer.Stop(); FsHint.Visibility = Visibility.Collapsed; };
            _reconnectTimer.Tick += (_, _) => { _reconnectTimer.Stop(); if (_currentUrl != null && _nowPlayingItem != null) PlayUrl(_currentUrl, _nowPlayingItem, isRetry: true); };

            VolumeSlider.Value = Math.Clamp(_settings.Volume, 0, 100);
            FsVolumeSlider.Value = VolumeSlider.Value;
            if (_settings.InfoPanelVisible) InfoPanel.Visibility = Visibility.Visible;
            _settings.BufferMs = Math.Clamp(_settings.BufferMs <= 0 ? 5000 : _settings.BufferMs, 1000, 30000);
            UpdateBufferButton();
            AutoFeedCheck.IsChecked = _settings.AutoSwitchFeeds;
            VersionText.Text = $"v{Updater.Current.ToString(3)}";
            CheckUpdatesBtn.ToolTip = $"Check for updates (v{Updater.Current.ToString(3)})";
            _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); FeedToast.Visibility = Visibility.Collapsed; };
            Loaded += async (_, _) =>
            {
                if (_afterUpdate && SavedLinesList.SelectedItem != null)
                {
                    Log.Write($"started after update to v{Updater.Current.ToString(3)}, reconnecting");
                    Connect_Click(this, new RoutedEventArgs());
                }
                if (_settings.AutoCheckUpdates && (DateTime.UtcNow - _settings.LastUpdateCheckUtc).TotalHours >= 12)
                {
                    await Task.Delay(4000);
                    await CheckForUpdatesAsync(manual: false);
                }
            };

            LoadSavedLinesIntoUi();
            StartLibVlcWarmup();
            PreviewKeyDown += MainWindow_PreviewKeyDown;
            SourceInitialized += (_, _) =>
            {
                WindowHelper.ApplyDarkTitleBar(this);
                try { _hook = new KeyboardHook(OnGlobalKey); } catch { _hook = null; }
            };
            Closing += (_, _) =>
            {
                SaveSettings();
                _hook?.Dispose();
                Mouse.OverrideCursor = null;
                _pingCts?.Cancel();
                _statsTimer.Stop();
                try { _mediaPlayer?.Stop(); } catch { }
                _relay.Dispose();
                _currentMedia?.Dispose();
                _mediaPlayer?.Dispose();
                _libVlc?.Dispose();
            };
        }

        // ===================== LOGIN =====================

        private void LoadSavedLinesIntoUi()
        {
            var profiles = ProfileStore.Load();
            SavedLinesList.ItemsSource = profiles;
            SavedLinesPanel.Visibility = profiles.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (profiles.Count > 0)
            {
                var last = profiles.FirstOrDefault(p => ProfileKey(p) == _settings.LastProfileKey) ?? profiles[0];
                SavedLinesList.SelectedItem = last;
            }
        }

        private static string ProfileKey(SavedProfile p) => $"{p.Username}@{p.ServerUrl}";

        private void SavedLinesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (SavedLinesList.SelectedItem is SavedProfile p)
            {
                ServerUrlBox.Text = p.ServerUrl;
                UsernameBox.Text = p.Username;
                PasswordBox.Password = ProfileStore.Decrypt(p.PasswordEncrypted);
                BackupServersBox.Text = p.BackupServers ?? "";
            }
        }

        private void RemoveLine_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is SavedProfile p)
            {
                ProfileStore.Remove(p);
                LoadSavedLinesIntoUi();
            }
        }

        private void PasswordBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) Connect_Click(sender, e);
        }

        private async void Connect_Click(object sender, RoutedEventArgs e)
        {
            var server = ServerUrlBox.Text.Trim();
            var user = UsernameBox.Text.Trim();
            string pass = this.PasswordBox.Password;

            if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(pass))
            {
                LoginStatus.Text = "Please fill in server URL, username and password.";
                return;
            }

            ConnectBtn.IsEnabled = false;
            LoginStatus.Foreground = (Brush)FindResource("TextMuted");
            LoginStatus.Text = "Connecting...";

            var backups = BackupServersBox.Text.Trim();
            var client = new XtreamClient(server, user, pass, XtreamClient.ParseServerList(backups));
            try
            {
                var (_, info) = await client.AuthenticateAsync();
                _client = client;
                Log.Write($"connected to {new Uri(client.BaseUrl).Authority} ({client.Servers.Count} server(s)) · {info}");

                var profile = new SavedProfile { Name = $"{user}@{server}", ServerUrl = server, Username = user, PasswordEncrypted = ProfileStore.Encrypt(pass), BackupServers = backups };
                if (RememberCheck.IsChecked == true) ProfileStore.Upsert(profile);
                var sameProfile = _settings.LastProfileKey == ProfileKey(profile);
                _settings.LastProfileKey = ProfileKey(profile);
                _restorePending = sameProfile && !string.IsNullOrEmpty(_settings.LastStreamId);

                LoginRoot.Visibility = Visibility.Collapsed;
                BrowseRoot.Visibility = Visibility.Visible;
                SetVideoOverlayActive(true);
                StatusText.Text = $"{new Uri(client.BaseUrl).Host} · {info}" + (client.Servers.Count > 1 ? $" · {client.Servers.Count - 1} backup server(s)" : "");

                if (_libVlc == null)
                {
                    StatusText.Text = "Starting the video engine...";
                    await (_libVlcWarmup ?? StartLibVlcWarmup());
                }
                InitVlc();
                StartPingLoop();
                _ = LoadAllLiveAsync();
                _epgTickTimer.Start();
                _statsTimer.Start();
                _ = LoadEpgGuideAsync();

                // restore last tab (triggers category load via Checked) or load live
                var tabBtn = _settings.LastTab switch { "Vod" => TabMovies, "Series" => TabSeries, _ => TabLive };
                if (tabBtn.IsChecked == true) await LoadCategoriesForCurrentTabAsync();
                else tabBtn.IsChecked = true;
            }
            catch (XtreamAuthException ex)
            {
                LoginStatus.Foreground = (Brush)FindResource("Danger");
                LoginStatus.Text = ex.Message;
            }
            catch (Exception ex)
            {
                LoginStatus.Foreground = (Brush)FindResource("Danger");
                LoginStatus.Text = "Unexpected error: " + ex.Message;
            }
            finally
            {
                ConnectBtn.IsEnabled = true;
            }
        }

        private void Disconnect_Click(object sender, RoutedEventArgs e)
        {
            if (_isFullscreen) ToggleFullscreen();
            SaveSettings();
            StopPlayback();
            _epgTickTimer.Stop();
            _statsTimer.Stop();
            _pingCts?.Cancel();
            _client = null;
            _allLive = new();
            _categories.Clear();
            _allItems.Clear();
            _displayed.Clear();
            CategoryList.ItemsSource = null;
            BrowseRoot.Visibility = Visibility.Collapsed;
            SetVideoOverlayActive(false);
            LoginRoot.Visibility = Visibility.Visible;
            LoginStatus.Text = "";
            LoadSavedLinesIntoUi();
        }

        private void SaveSettings()
        {
            _settings.Volume = VolumeSlider.Value;
            _settings.InfoPanelVisible = InfoPanel.Visibility == Visibility.Visible;
            _settings.LastTab = _currentTab.ToString();
            if (CategoryList.SelectedItem is Category c) _settings.LastCategoryId = c.CategoryId;
            if (_nowPlayingItem is { Kind: ItemKind.Live } np) _settings.LastStreamId = np.StreamId;
            SettingsStore.Save(_settings);
        }

        // ===================== TABS / CATEGORIES =====================

        private async void Tab_Checked(object sender, RoutedEventArgs e)
        {
            if (_client == null) return;
            _currentTab = sender == TabLive ? ItemKind.Live : sender == TabMovies ? ItemKind.Vod : ItemKind.Series;
            await LoadCategoriesForCurrentTabAsync();
        }

        private async Task LoadCategoriesForCurrentTabAsync()
        {
            if (_client == null) return;
            StatusText.Text = "Loading categories...";
            _categories = _currentTab switch
            {
                ItemKind.Live => await _client.GetLiveCategoriesAsync(),
                ItemKind.Vod => await _client.GetVodCategoriesAsync(),
                _ => await _client.GetSeriesCategoriesAsync()
            };
            CategorySearchBox.Text = "";          // a filter typed on another tab would hide everything here
            CategoryList.ItemsSource = _categories;
            ApplyCategoryFilter();
            _allItems.Clear();
            _displayed.Clear();
            ListHint.Text = "";

            if (_categories.Count == 0) { StatusText.Text = "No categories returned"; return; }

            var restore = _restorePending && _currentTab == ItemKind.Live
                ? _categories.FirstOrDefault(c => c.CategoryId == _settings.LastCategoryId)
                : null;
            CategoryList.SelectedItem = restore ?? _categories[0];
            if (restore != null) CategoryList.ScrollIntoView(restore);
            StatusText.Text = $"{_categories.Count} categories";
        }

        private async void CategoryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_client == null || CategoryList.SelectedItem is not Category cat) return;
            ListHint.Text = "Loading...";
            var tabAtRequest = _currentTab;

            List<BrowseItem> items = tabAtRequest switch
            {
                ItemKind.Live => (await _client.GetLiveStreamsAsync(cat.CategoryId))
                    .Select(c => new BrowseItem { Kind = ItemKind.Live, Name = c.Name, StreamId = c.StreamId, EpgChannelId = c.EpgChannelId, CategoryId = c.CategoryId, Icon = c.StreamIcon, Extension = "ts" })
                    .ToList(),
                ItemKind.Vod => (await _client.GetVodStreamsAsync(cat.CategoryId))
                    .Select(v => new BrowseItem { Kind = ItemKind.Vod, Name = v.Name, StreamId = v.StreamId, CategoryId = v.CategoryId, Icon = v.StreamIcon, Extension = string.IsNullOrWhiteSpace(v.ContainerExtension) ? "mp4" : v.ContainerExtension, NowTitle = string.IsNullOrWhiteSpace(v.Rating) || v.Rating == "0" ? "" : $"\u2605 {v.Rating}" })
                    .ToList(),
                _ => (await _client.GetSeriesAsync(cat.CategoryId))
                    .Select(s => new BrowseItem { Kind = ItemKind.Series, Name = s.Name, SeriesId = s.SeriesId, CategoryId = s.CategoryId, Icon = s.Cover, NowTitle = s.Genre ?? "" })
                    .ToList()
            };

            // user may have switched category/tab while we awaited
            if (CategoryList.SelectedItem != cat || _currentTab != tabAtRequest) return;

            _allItems = items;
            ApplyFilter();
            if (tabAtRequest == ItemKind.Live) RefreshDisplayedEpgLabels();
            UpdateListHint();

            if (_restorePending && tabAtRequest == ItemKind.Live)
            {
                _restorePending = false;
                var last = _allItems.FirstOrDefault(i => i.StreamId == _settings.LastStreamId);
                if (last != null && _client != null)
                {
                    ChannelList.SelectedItem = last;
                    ChannelList.ScrollIntoView(last);
                    PlayUrl(_client.LiveStreamUrl(last.StreamId, last.Extension), last);
                }
            }
        }

        // ===================== SEARCH =====================

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

        /// <summary>Every word of the query must appear (any order), ignoring case and accents: "bein 4k", "theatre".</summary>
        private static bool SearchMatches(string text, string query)
        {
            var ci = System.Globalization.CultureInfo.InvariantCulture.CompareInfo;
            const System.Globalization.CompareOptions opts = System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.IgnoreNonSpace;
            foreach (var word in query.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                if (ci.IndexOf(text ?? "", word, opts) < 0) return false;
            return true;
        }

        private void CategorySearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyCategoryFilter();

        private void ApplyCategoryFilter()
        {
            if (CategoryList.ItemsSource == null) { CategoryHeader.Text = "CATEGORIES"; return; }
            var q = CategorySearchBox.Text?.Trim() ?? "";
            var view = System.Windows.Data.CollectionViewSource.GetDefaultView(CategoryList.ItemsSource);
            // filtering only hides rows: the selected category (and its channel list) stays as it is
            view.Filter = q.Length == 0 ? null : o => o is Category c && SearchMatches(c.CategoryName, q);
            CategoryHeader.Text = q.Length == 0 ? "CATEGORIES" : $"CATEGORIES  ·  {view.Cast<object>().Count()} of {_categories.Count}";
        }

        private void CategorySearchBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            var first = System.Windows.Data.CollectionViewSource.GetDefaultView(CategoryList.ItemsSource)?.Cast<object>().FirstOrDefault();
            if (first != null) { CategoryList.SelectedItem = first; CategoryList.ScrollIntoView(first); }
            e.Handled = true;
        }

        private void ApplyFilter()
        {
            var q = SearchBox.Text?.Trim() ?? "";
            _displayed.Clear();
            IEnumerable<BrowseItem> src = _allItems;
            if (!string.IsNullOrEmpty(q))
                src = src.Where(i => SearchMatches(i.Name, q));
            foreach (var item in src) _displayed.Add(item);
            if (_currentTab == ItemKind.Live) RefreshDisplayedEpgLabels();
            if (_allItems.Count > 0) UpdateListHint();
        }

        private void UpdateListHint()
        {
            var noun = _currentTab == ItemKind.Live ? "channels" : _currentTab == ItemKind.Vod ? "movies" : "series";
            var searching = !string.IsNullOrWhiteSpace(SearchBox.Text);
            ListHint.Text = searching ? $"{_displayed.Count} of {_allItems.Count} {noun}" : $"{_allItems.Count} {noun}";
        }

        // ===================== EPG =====================

        private async Task LoadEpgGuideAsync()
        {
            if (_client == null) return;
            var prev = StatusText.Text;
            try
            {
                StatusText.Text = prev + " · loading guide...";
                await _epg.LoadAsync(_client.Http, _client.XmltvUrl());
                RefreshDisplayedEpgLabels();
                StatusText.Text = $"{prev} · guide: {_epg.ChannelEpg.Count} channels";
            }
            catch
            {
                StatusText.Text = prev + " · no program guide on this line";
            }
        }

        private async void RefreshEpg_Click(object sender, RoutedEventArgs e) => await LoadEpgGuideAsync();

        private void RefreshDisplayedEpgLabels()
        {
            if (!_epg.IsLoaded) return;
            foreach (var item in _displayed)
            {
                if (item.Kind != ItemKind.Live) continue;
                if (string.IsNullOrEmpty(item.EpgChannelId)) { item.NowTitle = ""; item.NowTimeRange = ""; item.NextTitle = ""; continue; }
                var (now, next) = _epg.GetNowNext(item.EpgChannelId);
                if (now != null)
                {
                    item.NowTitle = now.Title;
                    item.NowTimeRange = $"{now.StartUtc.ToLocalTime():HH:mm}–{now.StopUtc.ToLocalTime():HH:mm}";
                    item.NowProgress = Progress(now);
                }
                else
                {
                    item.NowTitle = "";
                    item.NowProgress = 0;
                    item.NowTimeRange = "";
                }
                item.NextTitle = next != null ? $"Next: {next.Title} · {next.StartUtc.ToLocalTime():HH:mm}" : "";
            }
            if (_nowPlayingItem is { Kind: ItemKind.Live }) UpdateNowPlayingBar(_nowPlayingItem);
        }

        private static double Progress(Programme p)
        {
            var total = (p.StopUtc - p.StartUtc).TotalSeconds;
            var elapsed = (DateTime.UtcNow - p.StartUtc).TotalSeconds;
            return total > 0 ? Math.Clamp(elapsed / total * 100.0, 0, 100) : 0;
        }

        private void UpdateNowPlayingBar(BrowseItem item)
        {
            NowPlayingChannel.Text = item.Name;
            if (item.Kind == ItemKind.Live && !string.IsNullOrEmpty(item.EpgChannelId) && _epg.IsLoaded)
            {
                var (now, next) = _epg.GetNowNext(item.EpgChannelId);
                NowPlayingProgram.Text = now != null
                    ? $"{now.Title}  ·  {now.StartUtc.ToLocalTime():HH:mm}–{now.StopUtc.ToLocalTime():HH:mm}" + (next != null ? $"     Next: {next.Title}" : "")
                    : "No guide data for this channel";
            }
            else
            {
                NowPlayingProgram.Text = string.IsNullOrEmpty(item.NowTitle) ? (item.Kind == ItemKind.Live ? "Live" : item.Kind.ToString()) : item.NowTitle;
            }
        }

        // ===================== LIST INTERACTION =====================

        private async void ChannelList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => await PlaySelectedAsync();

        private async void ChannelList_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) { e.Handled = true; await PlaySelectedAsync(); }
        }

        private async Task PlaySelectedAsync()
        {
            if (ChannelList.SelectedItem is not BrowseItem item || _client == null) return;
            switch (item.Kind)
            {
                case ItemKind.Live: PlayUrl(_client.LiveStreamUrl(item.StreamId, item.Extension), item); break;
                case ItemKind.Vod: PlayUrl(_client.VodStreamUrl(item.StreamId, item.Extension), item); break;
                case ItemKind.Series: await OpenSeriesPickerAsync(item); break;
            }
        }

        private async Task OpenSeriesPickerAsync(BrowseItem series)
        {
            if (_client == null) return;
            ListHint.Text = $"Loading episodes...";
            var info = await _client.GetSeriesInfoAsync(series.SeriesId);
            UpdateListHint();
            if (info?.Episodes == null || info.Episodes.Count == 0)
            {
                StatusText.Text = "No episode data returned for this series.";
                return;
            }
            var picker = new Views.SeriesEpisodesWindow(series.Name, info.Episodes) { Owner = this };
            _dialogOpen = true;
            bool ok;
            try { ok = picker.ShowDialog() == true; }
            finally { _dialogOpen = false; }
            if (ok && picker.SelectedEpisode != null)
            {
                var ep = picker.SelectedEpisode;
                var url = _client.SeriesStreamUrl(ep.Id, string.IsNullOrWhiteSpace(ep.ContainerExtension) ? "mp4" : ep.ContainerExtension);
                PlayUrl(url, new BrowseItem { Kind = ItemKind.Series, Name = $"{series.Name} — {ep.Title}", Icon = series.Icon });
            }
        }

        private void ZapChannel(int delta)
        {
            if (_client == null || _displayed.Count == 0 || _currentTab != ItemKind.Live) return;
            var idx = _nowPlayingItem != null ? _displayed.IndexOf(_nowPlayingItem) : -1;
            idx = idx < 0 ? 0 : (idx + delta + _displayed.Count) % _displayed.Count;
            var item = _displayed[idx];
            ChannelList.SelectedItem = item;
            ChannelList.ScrollIntoView(item);
            PlayUrl(_client.LiveStreamUrl(item.StreamId, item.Extension), item);
        }

        // ===================== PLAYBACK =====================

        private void InitVlc()
        {
            if (_libVlc != null) return;
            var sw = Stopwatch.StartNew();
            _libVlc = (_libVlcWarmup ?? StartLibVlcWarmup()).GetAwaiter().GetResult();
            Log.Write($"libvlc {_libVlc.Version} ready in {sw.ElapsedMilliseconds} ms");
            _mediaPlayer = new MediaPlayer(_libVlc) { EnableHardwareDecoding = true, Volume = (int)VolumeSlider.Value };
            VideoViewHost.MediaPlayer = _mediaPlayer;

            _mediaPlayer.Buffering += (_, e) => Dispatcher.BeginInvoke(() =>
            {
                _bufferCache = e.Cache;
                _lastBufferEventUtc = DateTime.UtcNow;
                if (e.Cache < 100)
                {
                    _bufferingSinceUtc ??= DateTime.UtcNow;
                    BufferBadge.Visibility = Visibility.Visible;
                    BufferText.Text = $"Buffering {e.Cache:0}%";
                }
                else _bufferingSinceUtc = null;
            });
            _mediaPlayer.Playing += (_, _) => Dispatcher.BeginInvoke(() =>
            {
                _streamErrored = false;
                _reconnectAttempts = 0;
                _lastProgressUtc = DateTime.UtcNow;
                BufferBadge.Visibility = Visibility.Collapsed;
                IdlePlaceholder.Visibility = Visibility.Collapsed;
                HealthBadge.Visibility = Visibility.Visible;
            });
            // Error/end are taken from each Media's own StateChanged (see StartMedia), not from the player: a late
            // "ended" from the channel we just left must not trigger a reconnect of the channel we just tuned to.
        }

        // LibVLC loads ~300 plugin DLLs; right after an install/update the antivirus scans each one (20 s seen),
        // so start it in the background at launch instead of freezing the window on Connect.
        private Task<LibVLC>? _libVlcWarmup;
        private Task<LibVLC> StartLibVlcWarmup() => _libVlcWarmup = Task.Run(() =>
        {
            Core.Initialize();
            return new LibVLC("--no-video-title-show", "--quiet");
        });

        private void OnStreamDropped(VLCState state)
        {
            if (_nowPlayingItem == null || _currentUrl == null) return;

            if (_nowPlayingItem.Kind != ItemKind.Live)
            {
                // VOD/series. Only a known length reached is a real end. VLC also says "ended" when the provider
                // refuses or drops the request before the film even opened (busy line, 406/403, overloaded server):
                // that used to show "Ended" after a moment of loading. Now: find out why, then reopen + resume.
                bool realEnd = state == VLCState.Ended && _vodLengthMs > 0 && _lastVodTimeMs >= _vodLengthMs - 20000;
                if (realEnd)
                {
                    Log.Write($"[{_nowPlayingItem.Name}] finished");
                    SetHealth("Ended", "TextMuted");
                    return;
                }
                if (_lastVodTimeMs - _vodProgressAnchorMs > 15000) _vodFailStreak = 0;   // it had been playing fine
                _vodFailStreak++;
                _resumeAtMs = Math.Max(0, _lastVodTimeMs - 3000);
                _vodProgressAnchorMs = _resumeAtMs;
                _streamErrored = true;   // keep StatsTick from overwriting the health text while we reopen
                Log.Write($"[{_nowPlayingItem.Name}] VOD {state} at {TimeSpan.FromMilliseconds(_lastVodTimeMs):hh\\:mm\\:ss}" +
                          $" (length {(_vodLengthMs > 0 ? TimeSpan.FromMilliseconds(_vodLengthMs).ToString(@"hh\:mm\:ss") : "unknown")}), failure {_vodFailStreak}");
                _reconnectTimer.Stop();
                _ = DiagnoseAndReopenVodAsync(++_playGen);
                return;
            }
            else Log.Write($"[{_nowPlayingItem.Name}] player reported {state}{(_session != null ? $" (relay {_session.State})" : " (direct)")}");

            // Never give up on live TV: a cafe screen has to come back by itself once the provider does.
            _streamErrored = true;
            _reconnectAttempts++;
            var wait = _reconnectAttempts <= 1 ? 0.3 : Math.Min(1.5 * _reconnectAttempts, 10);
            if (_reconnectAttempts > 6) SetHealth($"Stream down · retrying ({_reconnectAttempts})", "Danger");
            else SetHealth($"Reconnecting ({_reconnectAttempts})", "Warn");
            _reconnectTimer.Stop();
            _reconnectTimer.Interval = TimeSpan.FromSeconds(wait);
            _reconnectTimer.Start();
        }

        private void PlayUrl(string url, BrowseItem item, bool isRetry = false)
        {
            if (_mediaPlayer == null || _libVlc == null) InitVlc();

            if (!isRetry)
            {
                _reconnectTimer.Stop();
                _reconnectAttempts = 0;
                _channelBytes = 0;
                _playClock.Restart();
                _lastLostPictures = 0;
                _lostRecently = 0;
                _directFallback = false;
                _channelRecoveries = 0;
                _playerRestarts = 0;
                _watchdogStrikes = 0;
                _lastVodTimeMs = 0;
                _vodLengthMs = 0;
                _resumeAtMs = 0;
                _vodFailStreak = 0;
                _vodProgressAnchorMs = 0;
                Log.Write($"play [{item.Name}] ({item.Kind}) {Log.SafeUrl(url)}");
            }
            _hasPlayed = false;
            _lastReadBytes = 0;
            _lastDisplayed = 0;
            _lastAudioPlayed = 0;
            _bufferingSinceUtc = null;
            _lastProgressUtc = DateTime.UtcNow;
            _streamErrored = false;
            _nowPlayingItem = item;
            _currentUrl = url;
            UpdateNowPlayingBar(item);
            IdlePlaceholder.Visibility = Visibility.Collapsed;
            HealthBadge.Visibility = Visibility.Visible;
            SetHealth("Connecting", "TextMuted");

            var mediaUrl = url;
            bool viaRelay = item.Kind == ItemKind.Live && _settings.UseRelay && !_directFallback && _client != null;
            if (viaRelay)
            {
                // A player-only retry re-attaches to the relay that still holds the provider connection.
                if (!isRetry || _session == null || _session.IsStopped)
                {
                    if (_session != null) _channelRecoveries += _session.Recoveries;
                    _session = _relay.Start(BuildFeeds(item), item.Name, _settings.BufferMs, _settings.AutoSwitchFeeds);
                    _session.NotTs += s => Dispatcher.BeginInvoke(() => OnRelayNotTs(s));
                    _session.FeedChanged += (s, from, to, why) => Dispatcher.BeginInvoke(() => OnFeedChanged(s, from, to, why));
                    var started = _session;
                    _ = Task.Delay(15000).ContinueWith(_ => Dispatcher.BeginInvoke(() => { if (ReferenceEquals(started, _session)) _ = LogFeedOutcomeAsync(started, started.CurrentFeed); }));
                }
                mediaUrl = _session.LocalUrl;
            }
            Task? releasing = null;
            if (!viaRelay && _session != null)
            {
                _channelRecoveries += _session.Recoveries;
                releasing = _session.UpstreamTask;
                _relay.Stop();
                _session = null;
            }
            UpdateFeedButton();

            var gen = ++_playGen;
            if (releasing != null && !releasing.IsCompleted)
                _ = StartAfterReleaseAsync(releasing, gen, mediaUrl, item);   // 1-connection lines: free the live slot first
            else
                StartMedia(mediaUrl, item, viaRelay);

            if (_isFullscreen)
            {
                if (FsControls.Visibility == Visibility.Visible) UpdateFsTexts(item);
                else ShowOsd(item);
            }
            _ = Dispatcher.BeginInvoke(SaveSettings, DispatcherPriority.Background);
        }

        private void StartMedia(string mediaUrl, BrowseItem item, bool viaRelay)
        {
            var old = _currentMedia;
            var media = new Media(_libVlc!, new Uri(mediaUrl));
            media.AddOption($":network-caching={_settings.BufferMs}");
            if (!viaRelay) media.AddOption(":http-reconnect");
            if (item.Kind != ItemKind.Live && _resumeAtMs > 0) media.AddOption($":start-time={_resumeAtMs / 1000}");
            media.StateChanged += (_, e) =>
            {
                if (e.State is VLCState.Error or VLCState.Ended)
                    Dispatcher.BeginInvoke(() =>
                    {
                        // VLC can report Ended twice for one failed open: handle each media once
                        if (!ReferenceEquals(media, _currentMedia) || ReferenceEquals(media, _droppedMedia)) return;
                        _droppedMedia = media;
                        OnStreamDropped(e.State);
                    });
            };
            _currentMedia = media;
            _mediaStartedUtc = DateTime.UtcNow;
            _mediaPlayer!.Play(media);
            old?.Dispose();
        }

        private void OnRelayNotTs(RelaySession s)
        {
            if (!ReferenceEquals(s, _session) || _nowPlayingItem == null || _currentUrl == null) return;
            _reconnectTimer.Stop();
            _directFallback = true;
            _session = null;
            PlayUrl(_currentUrl, _nowPlayingItem, isRetry: true);
        }

        // Called every second from StatsTick for live channels: catches the cases where nothing errors but the
        // picture simply stops (provider trickling data, VLC wedged on corrupt input).
        private void LiveWatchdog(MediaStats st, VLCState state)
        {
            var now = DateTime.UtcNow;
            if (st.DisplayedPictures != _lastDisplayed || st.PlayedAudioBuffers != _lastAudioPlayed)
            {
                _lastProgressUtc = now;
                _watchdogStrikes = 0;
                _hasPlayed = true;
            }
            _lastDisplayed = st.DisplayedPictures;
            _lastAudioPlayed = st.PlayedAudioBuffers;
            if (_streamErrored || state == VLCState.Paused || _nowPlayingItem == null || _currentUrl == null) return;

            var frozen = (now - _lastProgressUtc).TotalSeconds;
            var s = _session;
            bool providerReconnecting = s is { State: UpstreamState.Recovering or UpstreamState.Connecting };

            // Provider connected but delivering slower than real time: take a fresh connection before the buffer runs dry.
            bool settling = (now - _mediaStartedUtc).TotalSeconds < _settings.BufferMs / 1000.0 + 5;
            if (_hasPlayed && !settling && s is { State: UpstreamState.Streaming })
            {
                var starving = (_bufferingSinceUtc is { } b && (now - b).TotalSeconds > 3) || frozen > 4;
                if (starving && s.RequestReconnect(frozen > 4 ? $"picture frozen {frozen:0} s while provider trickles data" : "player starving (provider slower than real time)"))
                    Log.Write($"[{_nowPlayingItem.Name}] watchdog: asked relay for a fresh provider connection");
            }

            var limit = _hasPlayed ? 12 : 30;
            if (frozen < limit || providerReconnecting) return;

            _watchdogStrikes++;
            _playerRestarts++;
            _lastProgressUtc = now;
            Log.Write($"[{_nowPlayingItem.Name}] watchdog: no picture/audio for {frozen:0} s, restarting {(_watchdogStrikes >= 2 || s == null ? "player + provider connection" : "player")} (strike {_watchdogStrikes})");
            if (_watchdogStrikes >= 2 && s != null)
            {
                _channelRecoveries += s.Recoveries;
                _relay.Stop();
                _session = null;
            }
            PlayUrl(_currentUrl, _nowPlayingItem, isRetry: true);
        }

        // ---------- live -> VOD hand-off ----------
        private async Task StartAfterReleaseAsync(Task releasing, int gen, string mediaUrl, BrowseItem item)
        {
            SetHealth("Opening", "TextMuted");
            await Task.WhenAny(releasing, Task.Delay(2500));
            await Task.Delay(400);                         // let the panel register the closed live connection
            if (gen != _playGen) return;
            StartMedia(mediaUrl, item, viaRelay: false);
        }

        // ---------- VOD failure: explain + reopen ----------
        private async Task DiagnoseAndReopenVodAsync(int gen)
        {
            var item = _nowPlayingItem; var url = _currentUrl;
            if (item == null || url == null) return;
            SetHealth($"Reopening ({_vodFailStreak})", "Warn");
            await Task.Delay(800);
            var (ok, status, detail) = await StreamProbe.ProbeAsync(url);
            if (gen != _playGen) return;

            string? reason = null;
            bool busy = false;
            if (!ok)
            {
                var (active, max) = _client != null ? await _client.GetConnectionsAsync() : (null, null);
                if (gen != _playGen) return;
                busy = active is int a0 && max is int m0 && m0 > 0 && a0 >= m0;
                if (active is int a && max is int m && m > 0 && a >= m)
                    reason = $"Line busy: {a}/{m} connection{(m == 1 ? "" : "s")} in use (another device is watching on this line)";
                else if (status != 0)
                    reason = $"Provider refused this title (HTTP {status})";
                else
                    reason = $"Provider not reachable ({detail})";
                Log.Write($"[{item.Name}] VOD check: {(status != 0 ? "HTTP " + status : detail)}; connections {active?.ToString() ?? "?"}/{max?.ToString() ?? "?"}");
            }

            // a title the provider refuses (403/404) while the line is free is broken on their side: don't keep trying
            bool brokenTitle = !ok && !busy && status is 403 or 404 or 410;
            if (_vodFailStreak > 6 || (brokenTitle && _vodFailStreak >= 3))
            {
                BufferBadge.Visibility = Visibility.Collapsed;
                SetHealth("Can't play", "Danger");
                NowPlayingProgram.Text = (reason ?? "Playback keeps stopping right after it starts") + ". Try again later or pick another title/version.";
                Log.Write($"[{item.Name}] VOD gave up after {_vodFailStreak - 1} reopen attempts: {reason ?? "unknown"}");
                return;
            }
            int wait = ok ? 0 : Math.Min(2 * _vodFailStreak, 8);
            if (reason != null)
            {
                SetHealth(reason.StartsWith("Line busy") ? "Line busy" : "Provider refused", "Warn");
                NowPlayingProgram.Text = $"{reason} - retrying in {wait} s";
            }
            await Task.Delay(300 + wait * 1000);
            if (gen != _playGen || _nowPlayingItem != item) return;
            PlayUrl(url, item, isRetry: true);
        }

        // ---------- backup feeds ----------
        private async Task LoadAllLiveAsync()
        {
            var c = _client;
            if (c == null) return;
            var all = await c.GetLiveStreamsAsync();
            if (_client == c && all.Count > 0)
            {
                _allLive = all;
                var groups = all.GroupBy(x => FeedMatcher.Parse(x.Name).Key).Count(g => g.Count() > 1);
                Log.Write($"live list: {all.Count} channels, {groups} with backup feeds");
            }
        }

        private List<RelayFeed> BuildFeeds(BrowseItem item)
        {
            var me = new LiveRef(item.StreamId, item.Name, item.Extension);
            IEnumerable<LiveRef> pool = _allLive.Count > 0
                ? _allLive.Select(c => new LiveRef(c.StreamId, c.Name, "ts"))
                : _allItems.Where(i => i.Kind == ItemKind.Live).Select(i => new LiveRef(i.StreamId, i.Name, i.Extension));
            var feeds = new List<RelayFeed>();
            foreach (var (r, fn) in FeedMatcher.FeedsFor(me, pool, x => x.Name, x => x.Id))
            {
                var label = fn.Label;
                if (feeds.Any(f => f.Label == label)) label = $"{label} #{feeds.Count + 1}";
                feeds.Add(new RelayFeed(label, r.Id, _client!.LiveStreamUrls(r.Id, r.Ext)));
            }
            if (feeds.Count > 1) Log.Write($"[{item.Name}] feeds: {string.Join(", ", feeds.Select(f => $"{f.Label} ({f.StreamId})"))}");
            return feeds;
        }

        private void UpdateFeedButton()
        {
            var s = _session;
            if (s == null || s.FeedCount < 2) { FeedBtn.Visibility = Visibility.Collapsed; return; }
            FeedBtn.Visibility = Visibility.Visible;
            var text = $"Feed: {s.CurrentFeed.Label} ({s.FeedIndex + 1}/{s.FeedCount})";
            if (!Equals(FeedBtn.Content, text)) FeedBtn.Content = text;
        }

        private void Feed_Click(object sender, RoutedEventArgs e)
        {
            var s = _session;
            if (s == null || s.FeedCount < 2) return;
            s.SwitchFeed((s.FeedIndex + 1) % s.FeedCount, "switched by hand");
        }

        private void AutoFeed_Changed(object sender, RoutedEventArgs e)
        {
            _settings.AutoSwitchFeeds = AutoFeedCheck.IsChecked == true;
            if (_session != null) _session.AutoSwitchFeeds = _settings.AutoSwitchFeeds;
            SettingsStore.Save(_settings);
        }

        private void OnFeedChanged(RelaySession s, RelayFeed from, RelayFeed to, string why)
        {
            if (!ReferenceEquals(s, _session)) return;
            UpdateFeedButton();
            ShowToast($"Now on {to.Label} feed  ·  {why}");
            _ = LogFeedOutcomeAsync(s, to);
        }

        // Diagnostics: did picture and sound keep going on the new feed (it may differ in fps / audio sample rate)?
        private async Task LogFeedOutcomeAsync(RelaySession s, RelayFeed to)
        {
            var m = _currentMedia;
            if (m == null) return;
            MediaStats a, b;
            try { a = m.Statistics; } catch { return; }
            await Task.Delay(8000);
            if (!ReferenceEquals(s, _session) || !ReferenceEquals(m, _currentMedia)) return;
            try { b = m.Statistics; } catch { return; }
            var pos = _mediaPlayer?.Time ?? 0;
            Log.Write($"[{s.Label}] 8 s on {to.Label}: video +{b.DecodedVideo - a.DecodedVideo} decoded / +{b.DisplayedPictures - a.DisplayedPictures} shown / +{b.LostPictures - a.LostPictures} lost, " +
                      $"audio +{b.DecodedAudio - a.DecodedAudio} decoded / +{b.PlayedAudioBuffers - a.PlayedAudioBuffers} played / +{b.LostAudioBuffers - a.LostAudioBuffers} lost, player clock {pos / 1000.0:0.0} s");
        }

        private void ShowToast(string text)
        {
            FeedToastText.Text = text;
            FeedToast.Visibility = Visibility.Visible;
            _toastTimer.Stop();
            _toastTimer.Start();
        }

        // ---------- updates ----------
        private async void CheckUpdates_Click(object sender, RoutedEventArgs e) => await CheckForUpdatesAsync(manual: true);

        private async Task CheckForUpdatesAsync(bool manual)
        {
            if (_updateBusy) return;
            _updateBusy = true;
            try
            {
                if (manual) ShowUpdateStatus("Checking for updates…", install: false);
                var latest = await Updater.GetLatestAsync();
                _settings.LastUpdateCheckUtc = DateTime.UtcNow;
                SettingsStore.Save(_settings);
                if (latest.Version > Updater.Current)
                {
                    _pendingUpdate = latest;
                    Log.Write($"update available: {latest.Tag} (running v{Updater.Current.ToString(3)})");
                    ShowUpdateStatus($"Update {latest.Tag} available", install: true);
                }
                else if (manual) ShowUpdateStatus($"Up to date (v{Updater.Current.ToString(3)})", install: false, autoHide: true);
            }
            catch (Exception ex)
            {
                Log.Write("update check failed: " + ex.Message);
                if (manual) ShowUpdateStatus(ex is UpdateFeedException ? ex.Message : "Update check failed: " + ex.Message, install: false, autoHide: true);
            }
            finally { _updateBusy = false; }
        }

        private async void ShowUpdateStatus(string text, bool install, bool autoHide = false)
        {
            UpdateText.Text = text; LoginUpdateText.Text = text;
            var iv = install ? Visibility.Visible : Visibility.Collapsed;
            UpdateInstallBtn.Visibility = iv; LoginUpdateInstallBtn.Visibility = iv;
            UpdatePill.Visibility = Visibility.Visible; LoginUpdatePanel.Visibility = Visibility.Visible;
            if (!autoHide) return;
            await Task.Delay(8000);
            if (UpdateText.Text == text) { UpdatePill.Visibility = Visibility.Collapsed; LoginUpdatePanel.Visibility = Visibility.Collapsed; }
        }

        private void UpdateDismiss_Click(object sender, RoutedEventArgs e) { UpdatePill.Visibility = Visibility.Collapsed; LoginUpdatePanel.Visibility = Visibility.Collapsed; }

        private async void UpdateInstall_Click(object sender, RoutedEventArgs e)
        {
            var u = _pendingUpdate;
            if (u == null || _updateBusy) return;
            _updateBusy = true;
            UpdateInstallBtn.IsEnabled = false; LoginUpdateInstallBtn.IsEnabled = false;
            try
            {
                var progress = new Progress<string>(p => { UpdateText.Text = $"{u.Tag}: {p}"; LoginUpdateText.Text = UpdateText.Text; });
                await Updater.InstallAsync(u, progress);
                SaveSettings();
                Application.Current.Shutdown();   // the setup / swap script restarts the new version
            }
            catch (Exception ex)
            {
                Log.Write("update install failed: " + ex.Message);
                ShowUpdateStatus("Update failed: " + ex.Message, install: true);
                UpdateInstallBtn.IsEnabled = true; LoginUpdateInstallBtn.IsEnabled = true;
            }
            finally { _updateBusy = false; }
        }

        // ---------- scrub bar ----------
        private bool IsVodPlaying => _nowPlayingItem is { Kind: not ItemKind.Live } && _mediaPlayer != null && _currentUrl != null;

        private void UpdateSeekUi()
        {
            var vis = IsVodPlaying ? Visibility.Visible : Visibility.Collapsed;
            if (SeekPanel.Visibility != vis) { SeekPanel.Visibility = vis; FsSeekPanel.Visibility = vis; }
            if (!IsVodPlaying) return;
            long len = _mediaPlayer!.Length, time = _mediaPlayer.Time;
            bool seekable = len > 0 && _mediaPlayer.IsSeekable;
            SeekSlider.IsEnabled = FsSeekSlider.IsEnabled = seekable;
            _seekUpdating = true;
            try
            {
                if (len > 0 && Math.Abs(SeekSlider.Maximum - len / 1000.0) > 0.5) { SeekSlider.Maximum = FsSeekSlider.Maximum = len / 1000.0; }
                // don't fight the user: no updates while dragging or right after a jump (VLC reports the old time briefly)
                if (!_seekDragging && (DateTime.UtcNow - _lastSeekUtc).TotalSeconds > 1.5 && time >= 0)
                    SeekSlider.Value = FsSeekSlider.Value = time / 1000.0;
            }
            finally { _seekUpdating = false; }
            var shown = _seekDragging ? (long)(SeekSlider.Value * 1000) : Math.Max(0, time);
            TimeText.Text = FsTimeText.Text = FormatClock(shown);
            DurationText.Text = FsDurationText.Text = len > 0 ? FormatClock(len) : "--:--";
            var glyph = _mediaPlayer.State == VLCState.Paused ? "\uE768" : "\uE769";
            if (!Equals(PlayPauseBtn.Content, glyph)) { PlayPauseBtn.Content = glyph; FsPlayPauseBtn.Content = glyph; }
        }

        private static string FormatClock(long ms)
        {
            var t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
            return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
        }

        private void SeekSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_seekUpdating) return;
            var s = (Slider)sender;
            if (_seekDragging) { TimeText.Text = FsTimeText.Text = FormatClock((long)(s.Value * 1000)); return; }
            SeekTo(s.Value);   // a click on the track (IsMoveToPointEnabled) or keyboard on the slider
        }

        private void SeekSlider_DragStarted(object sender, System.Windows.Controls.Primitives.DragStartedEventArgs e) => _seekDragging = true;

        private void SeekSlider_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
        {
            _seekDragging = false;
            SeekTo(((Slider)sender).Value);
        }

        private void SeekTo(double seconds)
        {
            if (!IsVodPlaying) return;
            long len = _mediaPlayer!.Length;
            if (len <= 0 || !_mediaPlayer.IsSeekable) return;
            long ms = (long)Math.Clamp(seconds * 1000, 0, Math.Max(0, len - 2000));
            _mediaPlayer.Time = ms;
            _lastSeekUtc = DateTime.UtcNow;
            _lastVodTimeMs = ms;            // a cut right after a jump resumes here, not at the old position
            _vodProgressAnchorMs = ms;
            _seekUpdating = true;
            try { SeekSlider.Value = FsSeekSlider.Value = ms / 1000.0; } finally { _seekUpdating = false; }
            TimeText.Text = FsTimeText.Text = FormatClock(ms);
            Log.Write($"[{_nowPlayingItem!.Name}] seek to {FormatClock(ms)} of {FormatClock(len)}");
            if (_isFullscreen) ShowFsControls();
        }

        private void SeekBy(int deltaSeconds)
        {
            if (!IsVodPlaying) return;
            var from = (DateTime.UtcNow - _lastSeekUtc).TotalSeconds < 1.5 ? SeekSlider.Value : _mediaPlayer!.Time / 1000.0;
            SeekTo(from + deltaSeconds);
        }

        private void PlayPause_Click(object sender, RoutedEventArgs e)
        {
            if (!IsVodPlaying) return;
            bool wasPaused = _mediaPlayer!.State == VLCState.Paused;
            _mediaPlayer.Pause();   // toggles
            Log.Write($"[{_nowPlayingItem!.Name}] {(wasPaused ? "resume" : "pause")} at {FormatClock(_mediaPlayer.Time)}");
            if (_isFullscreen) ShowFsControls();
        }

        private void UpdateBufferButton() => BufferBtn.Content = $"Buffer {_settings.BufferMs / 1000.0:0.#} s";

        private void Buffer_Click(object sender, RoutedEventArgs e)
        {
            var next = BufferSteps.FirstOrDefault(v => v > _settings.BufferMs);
            _settings.BufferMs = next == 0 ? BufferSteps[0] : next;
            UpdateBufferButton();
            SettingsStore.Save(_settings);
            // apply now; for live the relay keeps the provider connection so this costs no reconnect
            if (_nowPlayingItem != null && _currentUrl != null)
            {
                if (_nowPlayingItem.Kind != ItemKind.Live && _mediaPlayer != null) _resumeAtMs = Math.Max(0, _mediaPlayer.Time);
                PlayUrl(_currentUrl, _nowPlayingItem, isRetry: true);
            }
        }

        private void StopPlayback()
        {
            _playGen++;
            _reconnectTimer.Stop();
            try { _mediaPlayer?.Stop(); } catch { }
            _relay.Stop();
            _session = null;
            _nowPlayingItem = null;
            _currentUrl = null;
            _playClock.Reset();
            NowPlayingChannel.Text = "Nothing playing";
            NowPlayingProgram.Text = "Pick a channel and double-click it (or press Enter)";
            HealthBadge.Visibility = Visibility.Collapsed;
            BufferBadge.Visibility = Visibility.Collapsed;
            SeekPanel.Visibility = Visibility.Collapsed;
            FsSeekPanel.Visibility = Visibility.Collapsed;
            IdlePlaceholder.Visibility = Visibility.Visible;
            SetVideoAspect(0);
            ResetStatsUi();
        }

        private void Stop_Click(object sender, RoutedEventArgs e) => StopPlayback();

        // ===================== STATS =====================

        private void StartPingLoop()
        {
            _pingCts?.Cancel();
            _pingCts = new CancellationTokenSource();
            var ct = _pingCts.Token;
            if (_client == null) return;
            var uri = new Uri(_client.BaseUrl);
            var host = uri.Host; var port = uri.Port;

            _ = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        var sw = Stopwatch.StartNew();
                        using var tcp = new TcpClient();
                        var connect = tcp.ConnectAsync(host, port);
                        var done = await Task.WhenAny(connect, Task.Delay(3000, ct));
                        sw.Stop();
                        _pingText = done == connect && tcp.Connected ? $"{sw.ElapsedMilliseconds} ms" : "timeout";
                    }
                    catch { _pingText = "unreachable"; }
                    try { await Task.Delay(8000, ct); } catch { break; }
                }
            }, ct);
        }

        private static long NicBytesReceived()
        {
            long total = 0;
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    try { total += ni.GetIPv4Statistics().BytesReceived; } catch { }
                }
            }
            catch { }
            return total;
        }

        private void StatsTick()
        {
            ClockText.Text = DateTime.Now.ToString("ddd HH:mm");

            var elapsedSec = _tickClock.IsRunning ? _tickClock.Elapsed.TotalSeconds : 1.0;
            _tickClock.Restart();
            if (elapsedSec <= 0) elapsedSec = 1;

            // machine-wide download
            var nic = NicBytesReceived();
            if (_lastNicBytes > 0 && nic >= _lastNicBytes)
                StatNetwork.Text = FormatBitrate((nic - _lastNicBytes) * 8 / elapsedSec);
            _lastNicBytes = nic;

            StatPing.Text = _pingText;

            if (_mediaPlayer == null || _currentMedia == null || _nowPlayingItem == null)
            {
                return;
            }

            MediaStats st;
            try { st = _currentMedia.Statistics; } catch { return; }

            // stream bitrate from read-bytes delta (robust across libvlc versions)
            long read = st.ReadBytes;
            if (read < _lastReadBytes) _lastReadBytes = 0;
            var delta = read - _lastReadBytes;
            _lastReadBytes = read;
            if (delta > 0) { _channelBytes += delta; _sessionBytes += delta; }
            StatBitrate.Text = FormatBitrate(delta * 8 / elapsedSec);
            StatData.Text = FormatBytes(_sessionBytes);
            StatAvgBitrate.Text = _playClock.Elapsed.TotalSeconds > 2 ? FormatBitrate(_channelBytes * 8 / _playClock.Elapsed.TotalSeconds) : "—";
            StatElapsed.Text = _playClock.IsRunning ? FormatElapsed(_playClock.Elapsed) : "—";

            // frames
            var lostDelta = st.LostPictures - _lastLostPictures;
            _lastLostPictures = st.LostPictures;
            _lostRecently = lostDelta > 0 ? 10 : Math.Max(0, _lostRecently - 1);
            StatFrames.Text = $"{st.DisplayedPictures:N0} / {st.LostPictures:N0}";
            StatDemux.Text = $"{st.DemuxCorrupted:N0} / {st.DemuxDiscontinuity:N0}";

            // resolution + tracks
            uint w = 0, h = 0;
            if (_mediaPlayer.Size(0, ref w, ref h) && w > 0 && h > 0)
                StatResolution.Text = $"{w}×{h}{QualityTag(h)}";
            else
                StatResolution.Text = "—";

            try
            {
                var tracks = _currentMedia.Tracks;
                var v = tracks.FirstOrDefault(t => t.TrackType == TrackType.Video);
                var a = tracks.FirstOrDefault(t => t.TrackType == TrackType.Audio);
                if (v.TrackType == TrackType.Video)
                {
                    var fps = v.Data.Video.FrameRateDen > 0 ? (double)v.Data.Video.FrameRateNum / v.Data.Video.FrameRateDen : 0;
                    StatVideo.Text = FourCC(v.Codec) + (fps > 0 ? $" · {fps:0.##} fps" : "");
                    if (w == 0 && v.Data.Video.Width > 0) StatResolution.Text = $"{v.Data.Video.Width}×{v.Data.Video.Height}{QualityTag(v.Data.Video.Height)}";
                    if (v.Data.Video.Width > 0 && v.Data.Video.Height > 0)
                    {
                        double sar = v.Data.Video.SarNum > 0 && v.Data.Video.SarDen > 0 ? (double)v.Data.Video.SarNum / v.Data.Video.SarDen : 1.0;
                        SetVideoAspect(v.Data.Video.Width * sar / v.Data.Video.Height);
                    }
                    if (!ReferenceEquals(_diagMedia, _currentMedia) && st.DisplayedPictures > 25)
                    {
                        _diagMedia = _currentMedia;
                        Log.Write($"[{_nowPlayingItem.Name}] video: stream track {v.Data.Video.Width}x{v.Data.Video.Height} {FourCC(v.Codec)}, " +
                                  $"player output {w}x{h}, hw decoding requested {_mediaPlayer.EnableHardwareDecoding}, " +
                                  $"decoded {st.DecodedVideo} / shown {st.DisplayedPictures} / lost {st.LostPictures}");
                    }
                }
                else StatVideo.Text = "—";
                StatAudio.Text = a.TrackType == TrackType.Audio
                    ? $"{FourCC(a.Codec)} · {ChannelsLabel(a.Data.Audio.Channels)} · {a.Data.Audio.Rate / 1000.0:0.#} kHz"
                    : "—";
            }
            catch { }

            var state = _mediaPlayer.State;
            var s = _session;

            if (_nowPlayingItem.Kind == ItemKind.Live) LiveWatchdog(st, state);
            else
            {
                var t = _mediaPlayer.Time;
                if (t > 0 && state == VLCState.Playing) _lastVodTimeMs = t;
                var len = _mediaPlayer.Length;
                if (len > 0) _vodLengthMs = len;
            }

            UpdateSeekUi();

            // provider link + recoveries
            if (_nowPlayingItem.Kind != ItemKind.Live) StatLink.Text = "Direct (VOD, resumes on cut)";
            else if (s == null) StatLink.Text = _directFallback ? "Direct (not MPEG-TS)" : "Direct (relay off)";
            else StatLink.Text = s.State switch
            {
                UpstreamState.Streaming => $"OK · {FeedTag(s)}~{s.LastBufferEstimate:0} s buffered · {s.CurrentHost}",
                UpstreamState.Recovering => $"Reconnecting {(DateTime.UtcNow - s.RecoveringSinceUtc).TotalSeconds:0}s · {FeedTag(s)}{s.CurrentHost}",
                UpstreamState.Connecting => $"Connecting · {FeedTag(s)}{s.CurrentHost}",
                _ => "Idle"
            };
            var seamless = _channelRecoveries + (s?.Recoveries ?? 0);
            var lastIssue = s != null && s.LastIssue.Length > 0 ? $" · last {s.LastIssueAt:HH:mm} {s.LastIssue}" : "";
            StatRecoveries.Text = _nowPlayingItem.Kind != ItemKind.Live ? "—"
                : $"{seamless}" + (s is { FeedSwitches: > 0 } ? $" · {s.FeedSwitches} feed switch{(s.FeedSwitches == 1 ? "" : "es")}" : "") + (_playerRestarts > 0 ? $" · {_playerRestarts} restart{(_playerRestarts == 1 ? "" : "s")}" : "") + lastIssue;

            UpdateFeedButton();

            // picture-frozen badge (live): tell the room what's happening instead of a silent freeze
            var frozenFor = (DateTime.UtcNow - _lastProgressUtc).TotalSeconds;
            bool recentBuffering = _bufferCache < 100 && (DateTime.UtcNow - _lastBufferEventUtc).TotalSeconds < 2;
            if (_nowPlayingItem.Kind == ItemKind.Live && _hasPlayed && frozenFor > 2 && !recentBuffering)
            {
                BufferText.Text = s is { State: UpstreamState.Recovering } ? "Provider cut — reconnecting…" : "Waiting for provider…";
                BufferBadge.Visibility = Visibility.Visible;
            }
            else if (!recentBuffering) BufferBadge.Visibility = Visibility.Collapsed;

            // health verdict
            if (_streamErrored) { /* set by OnStreamDropped */ }
            else if (s is { State: UpstreamState.Recovering })
                SetHealth(frozenFor > 2 ? "Provider cut · reconnecting" : "Provider cut · buffer covering", "Warn");
            else if (_bufferCache < 100 && (DateTime.UtcNow - _lastBufferEventUtc).TotalSeconds < 2)
                SetHealth($"Buffering {_bufferCache:0}%", "Warn");
            else if (state == VLCState.Playing && _lostRecently > 0)
                SetHealth("Dropping frames", "Warn");
            else if (state == VLCState.Playing)
                SetHealth("Good", "Ok");
            else if (state == VLCState.Opening || state == VLCState.Buffering)
                SetHealth("Connecting", "TextMuted");
            else if (state == VLCState.Paused)
                SetHealth("Paused", "TextMuted");

            if (_isFullscreen && FsControls.Visibility == Visibility.Visible)
                FsStats.Text = string.Join("   ·   ", new[] { StatResolution.Text, StatVideo.Text, StatBitrate.Text, HealthText.Text }.Where(s => !string.IsNullOrEmpty(s) && s != "—"));
        }

        private static string FeedTag(RelaySession s) => s.FeedCount > 1 ? s.CurrentFeed.Label + " · " : "";

        private void SetHealth(string text, string brushKey)
        {
            HealthText.Text = text;
            StatHealth.Text = text;
            var brush = (Brush)FindResource(brushKey);
            HealthDot.Fill = brush;
            StatHealth.Foreground = brushKey == "TextMuted" ? (Brush)FindResource("Text") : brush;
        }

        private void ResetStatsUi()
        {
            foreach (var tb in new[] { StatResolution, StatVideo, StatAudio, StatBitrate, StatHealth, StatFrames, StatDemux, StatAvgBitrate, StatElapsed, StatLink, StatRecoveries })
                tb.Text = "—";
            StatHealth.Foreground = (Brush)FindResource("Text");
        }

        private static string QualityTag(uint h) => h >= 2100 ? "  4K" : h >= 1080 ? "  FHD" : h >= 720 ? "  HD" : h > 0 ? "  SD" : "";
        private static string ChannelsLabel(uint ch) => ch switch { 1 => "Mono", 2 => "Stereo", 6 => "5.1", 8 => "7.1", _ => $"{ch} ch" };

        private static string FourCC(uint c)
        {
            var s = new string(new[] { (char)(c & 0xFF), (char)((c >> 8) & 0xFF), (char)((c >> 16) & 0xFF), (char)((c >> 24) & 0xFF) }).Trim().ToLowerInvariant();
            return s switch
            {
                "h264" or "avc1" => "H.264",
                "hevc" or "h265" or "hvc1" or "hev1" => "HEVC",
                "mp4v" or "xvid" or "divx" => "MPEG-4",
                "mpgv" or "mp2v" => "MPEG-2",
                "vp09" or "vp90" => "VP9",
                "av01" => "AV1",
                "mp4a" or "aac" => "AAC",
                "a52" or "ac-3" or "ac3" => "AC-3",
                "eac3" or "ec-3" => "E-AC-3",
                "mpga" or "mp3" or "mp2" => "MP3",
                "dts" => "DTS",
                "opus" => "Opus",
                _ => s.ToUpperInvariant()
            };
        }

        private static string FormatBitrate(double bitsPerSec)
        {
            if (bitsPerSec < 0) bitsPerSec = 0;
            return bitsPerSec >= 1_000_000 ? $"{bitsPerSec / 1_000_000:0.00} Mbps" : $"{bitsPerSec / 1000:0} kbps";
        }

        private static string FormatBytes(long b) =>
            b >= 1L << 30 ? $"{b / (double)(1L << 30):0.00} GB" : $"{b / (double)(1L << 20):0.0} MB";

        private static string FormatElapsed(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes:00}m" : $"{t.Minutes}m {t.Seconds:00}s";

        // ===================== OSD / OVERLAY =====================

        private void ShowOsd(BrowseItem item)
        {
            OsdChannel.Text = item.Name;
            if (item.Kind == ItemKind.Live && !string.IsNullOrEmpty(item.EpgChannelId) && _epg.IsLoaded)
            {
                var (now, next) = _epg.GetNowNext(item.EpgChannelId);
                OsdProgram.Text = now != null ? $"{now.Title}  ·  {now.StartUtc.ToLocalTime():HH:mm}–{now.StopUtc.ToLocalTime():HH:mm}" : "No guide data";
                OsdProgress.Value = now != null ? Progress(now) : 0;
                OsdProgress.Visibility = now != null ? Visibility.Visible : Visibility.Collapsed;
                OsdNext.Text = next != null ? $"Next: {next.Title}" : "";
            }
            else
            {
                OsdProgram.Text = item.NowTitle;
                OsdProgress.Visibility = Visibility.Collapsed;
                OsdNext.Text = "";
            }
            Osd.BeginAnimation(OpacityProperty, null);
            Osd.Opacity = 1;
            Osd.Visibility = Visibility.Visible;
            _osdTimer.Stop();
            _osdTimer.Start();
        }

        private void FadeOutOsd()
        {
            var anim = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(350));
            anim.Completed += (_, _) => { if (Osd.Opacity < 0.05) Osd.Visibility = Visibility.Collapsed; };
            Osd.BeginAnimation(OpacityProperty, anim);
        }

        private void Overlay_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            Overlay.Focus();
            if (e.ClickCount == 2) ToggleFullscreen();
        }

        private void Overlay_MouseMove(object sender, MouseEventArgs e)
        {
            if (_isFullscreen) ShowFsControls();
        }

        private void Overlay_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            VolumeSlider.Value = Math.Clamp(VolumeSlider.Value + (e.Delta > 0 ? 5 : -5), 0, 100);
            if (_isFullscreen) ShowFsControls();
            e.Handled = true;
        }

        // Polls the OS cursor position: works regardless of which HWND (video / overlay / main) owns the mouse.
        private void PointerTick()
        {
            if (!_isFullscreen) return;
            if (!Native.GetCursorPos(out var p)) return;
            var moved = Math.Abs(p.X - _lastCursor.X) > 2 || Math.Abs(p.Y - _lastCursor.Y) > 2;
            _lastCursor = p;
            // the cursor is polled desktop-wide: ignore movement on the other monitors
            if (moved && IsCursorOverWindow(p)) ShowFsControls();
        }

        private bool IsCursorOverWindow(Native.POINT p)
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero || !Native.GetWindowRect(hwnd, out var r)) return true;
            return p.X >= r.Left && p.X < r.Right && p.Y >= r.Top && p.Y < r.Bottom;
        }

        // ---------- video overlay window ----------
        // LibVLCSharp.WPF draws the overlay (badges, fullscreen controls) in its own transparent window on top of the
        // video. It is not hidden when the browse UI collapses, so after Disconnect it sat over the login card and
        // swallowed every click there. Hide it while logged out; also make it click-through in case it re-appears.
        private void SetVideoOverlayActive(bool active)
        {
            Overlay.IsHitTestVisible = active;
            Overlay.Background = active ? new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)) : Brushes.Transparent;
            IdlePlaceholder.Visibility = active && _nowPlayingItem == null ? Visibility.Visible : Visibility.Collapsed;
            var w = Window.GetWindow(Overlay);
            if (w == null || ReferenceEquals(w, this)) return;
            if (active) { if (!w.IsVisible) w.Show(); }
            else if (w.IsVisible) w.Hide();
        }

        // ---------- letterboxing ----------
        private double _videoAspect;   // display aspect ratio of the current video, 0 = unknown

        private void SetVideoAspect(double aspect)
        {
            if (Math.Abs(aspect - _videoAspect) < 0.005) return;
            _videoAspect = aspect;
            ApplyVideoFit();
        }

        private void VideoArea_SizeChanged(object sender, SizeChangedEventArgs e) => ApplyVideoFit();

        private void ApplyVideoFit()
        {
            double aw = VideoArea.ActualWidth, ah = VideoArea.ActualHeight;
            if (_videoAspect <= 0 || aw < 10 || ah < 10)
            {
                VideoViewHost.Width = double.NaN; VideoViewHost.Height = double.NaN;
                if (_mediaPlayer != null) _mediaPlayer.AspectRatio = null;
                return;
            }
            double w = aw, h = aw / _videoAspect;
            if (h > ah) { h = ah; w = ah * _videoAspect; }
            w = Math.Floor(w); h = Math.Floor(h);
            VideoViewHost.Width = w; VideoViewHost.Height = h;
            // tell VLC the surface's exact shape so it fills it edge to edge (same ratio as the video: no distortion)
            if (_mediaPlayer != null) _mediaPlayer.AspectRatio = $"{(int)w}:{(int)h}";
        }

        private void ShowFsControls()
        {
            Mouse.OverrideCursor = null;
            if (_nowPlayingItem != null) UpdateFsTexts(_nowPlayingItem);
            else { FsChannel.Text = "Nothing playing"; FsProgram.Text = ""; FsStats.Text = ""; }
            FsControls.Visibility = Visibility.Visible;
            _osdTimer.Stop();
            Osd.BeginAnimation(OpacityProperty, null);
            Osd.Visibility = Visibility.Collapsed;
            _fsHideTimer.Stop();
            _fsHideTimer.Start();
        }

        private void HideFsControls()
        {
            if (!_isFullscreen) { _fsHideTimer.Stop(); return; }
            if (FsControls.IsMouseOver) return; // keep while the pointer rests on the bar; timer keeps ticking
            if (IsVodPlaying && _mediaPlayer!.State == VLCState.Paused) return; // paused film: keep the controls up
            _fsHideTimer.Stop();
            FsControls.Visibility = Visibility.Collapsed;
            Mouse.OverrideCursor = Cursors.None;
        }

        private void UpdateFsTexts(BrowseItem item)
        {
            FsChannel.Text = item.Name;
            if (item.Kind == ItemKind.Live && !string.IsNullOrEmpty(item.EpgChannelId) && _epg.IsLoaded)
            {
                var (now, next) = _epg.GetNowNext(item.EpgChannelId);
                FsProgram.Text = now != null
                    ? $"{now.Title}  ·  {now.StartUtc.ToLocalTime():HH:mm}–{now.StopUtc.ToLocalTime():HH:mm}" + (next != null ? $"     Next: {next.Title}" : "")
                    : "No guide data";
            }
            else FsProgram.Text = item.NowTitle;
        }

        private void FsPrev_Click(object sender, RoutedEventArgs e) { ZapChannel(-1); ShowFsControls(); }
        private void FsNext_Click(object sender, RoutedEventArgs e) { ZapChannel(+1); ShowFsControls(); }

        private void Overlay_KeyDown(object sender, KeyEventArgs e)
        {
            if (HandleGlobalKey(e.Key)) e.Handled = true;
        }

        private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            // Fallback path; when the low-level hook handles a key it swallows it, so this never double-fires.
            if (Keyboard.FocusedElement is TextBoxBase or System.Windows.Controls.PasswordBox) return;
            if (HandleGlobalKey(e.Key)) e.Handled = true;
        }

        // Called from the keyboard hook (UI thread). Decide fast, act asynchronously, return true to swallow.
        private bool OnGlobalKey(Key key)
        {
            if (_dialogOpen || BrowseRoot.Visibility != Visibility.Visible) return false;
            if (!Native.IsForegroundProcessOurs()) return false;
            if (Keyboard.FocusedElement is TextBoxBase or System.Windows.Controls.PasswordBox) return false;
            if (!IsGlobalKey(key)) return false;
            Dispatcher.BeginInvoke(() => HandleGlobalKey(key));
            return true;
        }

        private bool IsGlobalKey(Key key) => key switch
        {
            Key.Escape => _isFullscreen,
            Key.F11 or Key.F or Key.M => true,
            Key.I => !_isFullscreen,
            Key.Up or Key.Down or Key.PageUp or Key.PageDown => _isFullscreen,
            Key.Space or Key.Left or Key.Right => IsVodPlaying,
            _ => false
        };

        private bool HandleGlobalKey(Key key)
        {
            if (BrowseRoot.Visibility != Visibility.Visible) return false;
            switch (key)
            {
                case Key.Escape when _isFullscreen: ToggleFullscreen(); return true;
                case Key.F11: ToggleFullscreen(); return true;
                case Key.F: ToggleFullscreen(); return true;
                case Key.M: Mute_Click(this, new RoutedEventArgs()); if (_isFullscreen) ShowFsControls(); return true;
                case Key.I when !_isFullscreen: Info_Click(this, new RoutedEventArgs()); return true;
                case Key.Up or Key.PageUp when _isFullscreen: ZapChannel(-1); return true;
                case Key.Down or Key.PageDown when _isFullscreen: ZapChannel(+1); return true;
                case Key.Space when IsVodPlaying: PlayPause_Click(this, new RoutedEventArgs()); return true;
                case Key.Left when IsVodPlaying: SeekBy(-10); return true;
                case Key.Right when IsVodPlaying: SeekBy(+10); return true;
                default: return false;
            }
        }

        // ===================== CONTROLS =====================

        private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_mediaPlayer != null) _mediaPlayer.Volume = (int)e.NewValue;
            if (VolumeText != null) VolumeText.Text = $"{(int)e.NewValue}%";
            if (FsVolumeSlider != null && !_syncingVolume)
            {
                _syncingVolume = true;
                FsVolumeSlider.Value = e.NewValue;
                _syncingVolume = false;
            }
        }

        private void FsVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_syncingVolume || VolumeSlider == null) return;
            _syncingVolume = true;
            VolumeSlider.Value = e.NewValue;
            _syncingVolume = false;
            if (_isFullscreen) { _fsHideTimer.Stop(); _fsHideTimer.Start(); }
        }

        private void Mute_Click(object sender, RoutedEventArgs e)
        {
            if (_mediaPlayer == null) return;
            _mediaPlayer.Mute = !_mediaPlayer.Mute;
            var glyph = _mediaPlayer.Mute ? "\uE74F" : "\uE767";
            MuteBtn.Content = glyph;
            FsMuteBtn.Content = glyph;
        }

        private void Info_Click(object sender, RoutedEventArgs e)
        {
            InfoPanel.Visibility = InfoPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            _settings.InfoPanelVisible = InfoPanel.Visibility == Visibility.Visible;
        }

        private void Fullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

        private void ToggleFullscreen()
        {
            if (BrowseRoot.Visibility != Visibility.Visible) return;
            _isFullscreen = !_isFullscreen;
            var cols = MainGrid.ColumnDefinitions;

            if (_isFullscreen)
            {
                _savedCols = cols.Take(4).Select(c => c.Width).ToArray();
                for (int i = 0; i < 4; i++) cols[i].Width = new GridLength(0);
                TopBar.Visibility = Visibility.Collapsed;
                NowPlayingHeader.Visibility = Visibility.Collapsed;
                ControlsBar.Visibility = Visibility.Collapsed;
                InfoPanel.Visibility = Visibility.Collapsed;

                _prevState = WindowState;
                WindowStyle = WindowStyle.None;
                ResizeMode = ResizeMode.NoResize;
                if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
                WindowState = WindowState.Maximized;
                FullscreenBtn.Content = "\uE73F";
                Native.GetCursorPos(out _lastCursor);
                _pointerTimer.Start();
                ShowFsControls();                 // visible immediately, with the Exit button; auto-hides after 3 s idle
                FsHint.Visibility = Visibility.Visible;
                _hintTimer.Stop(); _hintTimer.Start();
                Overlay.Focus();
            }
            else
            {
                for (int i = 0; i < _savedCols.Length; i++) cols[i].Width = _savedCols[i];
                TopBar.Visibility = Visibility.Visible;
                NowPlayingHeader.Visibility = Visibility.Visible;
                ControlsBar.Visibility = Visibility.Visible;
                InfoPanel.Visibility = _settings.InfoPanelVisible ? Visibility.Visible : Visibility.Collapsed;

                WindowStyle = WindowStyle.SingleBorderWindow;
                ResizeMode = ResizeMode.CanResize;
                WindowState = _prevState == WindowState.Minimized ? WindowState.Normal : _prevState;
                FullscreenBtn.Content = "\uE740";
                _pointerTimer.Stop();
                _fsHideTimer.Stop();
                _hintTimer.Stop();
                Mouse.OverrideCursor = null;
                FsControls.Visibility = Visibility.Collapsed;
                FsHint.Visibility = Visibility.Collapsed;
                Osd.Visibility = Visibility.Collapsed;
            }
        }
    }
}
