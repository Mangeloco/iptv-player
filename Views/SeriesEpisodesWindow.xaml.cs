using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using IptvPlayer.Models;
using IptvPlayer.Services;

namespace IptvPlayer.Views
{
    public partial class SeriesEpisodesWindow : Window
    {
        private sealed class EpisodeRow
        {
            public string Display { get; init; } = "";
            public SeriesEpisode Episode { get; init; } = new();
        }

        private readonly Dictionary<string, List<SeriesEpisode>> _episodesBySeason;
        public SeriesEpisode? SelectedEpisode { get; private set; }

        public SeriesEpisodesWindow(string seriesName, Dictionary<string, List<SeriesEpisode>> episodesBySeason)
        {
            InitializeComponent();
            SourceInitialized += (_, _) => WindowHelper.ApplyDarkTitleBar(this);
            _episodesBySeason = episodesBySeason;
            TitleText.Text = seriesName;

            var seasons = episodesBySeason.Keys
                .OrderBy(k => int.TryParse(k, out var n) ? n : int.MaxValue)
                .Select(k => $"Season {k}")
                .ToList();
            SeasonList.ItemsSource = seasons;
            if (seasons.Count > 0) SeasonList.SelectedIndex = 0;
            PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { DialogResult = false; } };
        }

        private void SeasonList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (SeasonList.SelectedItem is not string label) return;
            var key = label.Replace("Season ", "");
            if (!_episodesBySeason.TryGetValue(key, out var episodes)) return;

            EpisodeList.ItemsSource = episodes
                .OrderBy(ep => int.TryParse(ep.EpisodeNum, out var n) ? n : 0)
                .Select(ep => new EpisodeRow
                {
                    Display = $"E{ep.EpisodeNum}  ·  {(string.IsNullOrWhiteSpace(ep.Title) ? "Episode " + ep.EpisodeNum : ep.Title)}",
                    Episode = ep
                })
                .ToList();
            if (EpisodeList.Items.Count > 0) EpisodeList.SelectedIndex = 0;
        }

        private void EpisodeList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => TryConfirm();
        private void Play_Click(object sender, RoutedEventArgs e) => TryConfirm();

        private void TryConfirm()
        {
            if (EpisodeList.SelectedItem is not EpisodeRow row) return;
            SelectedEpisode = row.Episode;
            DialogResult = true;
        }
    }
}
