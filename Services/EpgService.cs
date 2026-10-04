using System.Globalization;
using System.Net.Http;
using System.Xml;
using IptvPlayer.Models;

namespace IptvPlayer.Services
{
    // Downloads the provider's full XMLTV guide in a single request and indexes it by
    // channel id, so "now/next" for hundreds of channels doesn't require hundreds of API calls.
    public class EpgService
    {
        public Dictionary<string, List<Programme>> ChannelEpg { get; private set; } = new();
        public DateTime LoadedAtUtc { get; private set; }
        public bool IsLoaded { get; private set; }

        public async Task LoadAsync(HttpClient http, string url, CancellationToken ct = default)
        {
            var dict = new Dictionary<string, List<Programme>>();
            using var stream = await http.GetStreamAsync(url, ct);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Ignore,
                IgnoreComments = true,
                IgnoreWhitespace = true,
                Async = true
            });

            while (await reader.ReadAsync())
            {
                if (reader.NodeType != XmlNodeType.Element || reader.Name != "programme") continue;

                var channelId = reader.GetAttribute("channel");
                var start = ParseXmltvTime(reader.GetAttribute("start"));
                var stop = ParseXmltvTime(reader.GetAttribute("stop"));
                string title = "", desc = "";

                using (var sub = reader.ReadSubtree())
                {
                    await sub.ReadAsync();
                    while (await sub.ReadAsync())
                    {
                        if (sub.NodeType == XmlNodeType.Element && sub.Name == "title")
                            title = await sub.ReadElementContentAsStringAsync();
                        else if (sub.NodeType == XmlNodeType.Element && sub.Name == "desc")
                            desc = await sub.ReadElementContentAsStringAsync();
                    }
                }

                if (!string.IsNullOrEmpty(channelId))
                {
                    if (!dict.TryGetValue(channelId, out var list))
                    {
                        list = new List<Programme>();
                        dict[channelId] = list;
                    }
                    list.Add(new Programme { Title = title, Description = desc, StartUtc = start, StopUtc = stop });
                }
            }

            foreach (var kv in dict)
                kv.Value.Sort((a, b) => a.StartUtc.CompareTo(b.StartUtc));

            ChannelEpg = dict;
            LoadedAtUtc = DateTime.UtcNow;
            IsLoaded = true;
        }

        private static DateTime ParseXmltvTime(string? s)
        {
            if (string.IsNullOrEmpty(s) || s.Length < 14) return default;
            try
            {
                var datePart = s.Substring(0, 14);
                var dt = DateTime.ParseExact(datePart, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None);
                var offsetPart = s.Length > 15 ? s.Substring(15).Trim() : "+0000";
                if (offsetPart.Length < 4) return DateTime.SpecifyKind(dt, DateTimeKind.Utc);
                var sign = offsetPart.StartsWith("-") ? -1 : 1;
                offsetPart = offsetPart.TrimStart('+', '-');
                var hours = int.Parse(offsetPart.Substring(0, 2));
                var mins = int.Parse(offsetPart.Substring(2, 2));
                var offsetMinutes = sign * (hours * 60 + mins);
                return DateTime.SpecifyKind(dt.AddMinutes(-offsetMinutes), DateTimeKind.Utc);
            }
            catch
            {
                return default;
            }
        }

        public (Programme? now, Programme? next) GetNowNext(string? channelId)
        {
            if (string.IsNullOrEmpty(channelId) || !ChannelEpg.TryGetValue(channelId, out var list) || list.Count == 0)
                return (null, null);

            var now = DateTime.UtcNow;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].StartUtc <= now && now < list[i].StopUtc)
                    return (list[i], i + 1 < list.Count ? list[i + 1] : null);
                if (list[i].StartUtc > now)
                    return (null, list[i]);
            }
            return (null, null);
        }

        public List<Programme> GetFullGuide(string? channelId)
        {
            if (string.IsNullOrEmpty(channelId) || !ChannelEpg.TryGetValue(channelId, out var list))
                return new List<Programme>();
            return list;
        }
    }
}
