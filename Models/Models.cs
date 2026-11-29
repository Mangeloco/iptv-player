using System.ComponentModel;
using Newtonsoft.Json;

namespace IptvPlayer.Models
{
    public class Category
    {
        [JsonProperty("category_id")] public string CategoryId { get; set; } = "";
        [JsonProperty("category_name")] public string CategoryName { get; set; } = "";
        [JsonProperty("parent_id")] public string ParentId { get; set; } = "";

        public override string ToString() => CategoryName;
    }

    public class LiveChannel : INotifyPropertyChanged
    {
        [JsonProperty("num")] public string Num { get; set; } = "";
        [JsonProperty("name")] public string Name { get; set; } = "";
        [JsonProperty("stream_id")] public string StreamId { get; set; } = "";
        [JsonProperty("stream_icon")] public string StreamIcon { get; set; } = "";
        [JsonProperty("epg_channel_id")] public string EpgChannelId { get; set; } = "";
        [JsonProperty("category_id")] public string CategoryId { get; set; } = "";
        [JsonProperty("tv_archive")] public string TvArchive { get; set; } = "";

        private string _nowTitle = "";
        [JsonIgnore]
        public string NowTitle { get => _nowTitle; set { _nowTitle = value; OnChanged(nameof(NowTitle)); } }

        private string _nowTimeRange = "";
        [JsonIgnore]
        public string NowTimeRange { get => _nowTimeRange; set { _nowTimeRange = value; OnChanged(nameof(NowTimeRange)); } }

        private double _nowProgress;
        [JsonIgnore]
        public double NowProgress { get => _nowProgress; set { _nowProgress = value; OnChanged(nameof(NowProgress)); } }

        private string _nextTitle = "";
        [JsonIgnore]
        public string NextTitle { get => _nextTitle; set { _nextTitle = value; OnChanged(nameof(NextTitle)); } }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public class VodStream
    {
        [JsonProperty("num")] public string Num { get; set; } = "";
        [JsonProperty("name")] public string Name { get; set; } = "";
        [JsonProperty("stream_id")] public string StreamId { get; set; } = "";
        [JsonProperty("stream_icon")] public string StreamIcon { get; set; } = "";
        [JsonProperty("rating")] public string Rating { get; set; } = "";
        [JsonProperty("category_id")] public string CategoryId { get; set; } = "";
        [JsonProperty("container_extension")] public string ContainerExtension { get; set; } = "mp4";
    }

    public class SeriesItem
    {
        [JsonProperty("num")] public string Num { get; set; } = "";
        [JsonProperty("name")] public string Name { get; set; } = "";
        [JsonProperty("series_id")] public string SeriesId { get; set; } = "";
        [JsonProperty("cover")] public string Cover { get; set; } = "";
        [JsonProperty("plot")] public string Plot { get; set; } = "";
        [JsonProperty("genre")] public string Genre { get; set; } = "";
        [JsonProperty("rating")] public string Rating { get; set; } = "";
        [JsonProperty("category_id")] public string CategoryId { get; set; } = "";
    }

    public class SeriesEpisode
    {
        [JsonProperty("id")] public string Id { get; set; } = "";
        [JsonProperty("episode_num")] public string EpisodeNum { get; set; } = "";
        [JsonProperty("title")] public string Title { get; set; } = "";
        [JsonProperty("container_extension")] public string ContainerExtension { get; set; } = "mp4";
    }

    public class SeriesInfo
    {
        [JsonProperty("info")] public JsonExtensionOrNull? Info { get; set; }
        [JsonProperty("episodes")] public Dictionary<string, List<SeriesEpisode>>? Episodes { get; set; }
    }

    // placeholder so SeriesInfo compiles without a full info model
    public class JsonExtensionOrNull { }

    public class Programme
    {
        public string Title = "";
        public string Description = "";
        public DateTime StartUtc;
        public DateTime StopUtc;
    }

    public enum ItemKind { Live, Vod, Series }

    // Unified row for the middle list so Live/Movies/Series can share one ListBox + template.
    public class BrowseItem : INotifyPropertyChanged
    {
        public ItemKind Kind { get; set; }
        public string Name { get; set; } = "";
        public string StreamId { get; set; } = "";
        public string SeriesId { get; set; } = "";
        public string Extension { get; set; } = "mp4";
        public string EpgChannelId { get; set; } = "";
        public string CategoryId { get; set; } = "";
        public string Icon { get; set; } = "";

        private string _nowTitle = "";
        public string NowTitle { get => _nowTitle; set { _nowTitle = value; OnChanged(nameof(NowTitle)); } }

        private string _nowTimeRange = "";
        public string NowTimeRange { get => _nowTimeRange; set { _nowTimeRange = value; OnChanged(nameof(NowTimeRange)); } }

        private double _nowProgress;
        public double NowProgress { get => _nowProgress; set { _nowProgress = value; OnChanged(nameof(NowProgress)); } }

        private string _nextTitle = "";
        public string NextTitle { get => _nextTitle; set { _nextTitle = value; OnChanged(nameof(NextTitle)); } }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public class SavedProfile
    {
        public string Name { get; set; } = "";
        public string ServerUrl { get; set; } = "";
        public string Username { get; set; } = "";
        public string PasswordEncrypted { get; set; } = "";
        /// <summary>Other DNS/URLs the provider gave for the same line (free text, comma/newline separated).</summary>
        public string BackupServers { get; set; } = "";
    }
}
