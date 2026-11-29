using System.Text.RegularExpressions;

namespace IptvPlayer.Services
{
    /// <summary>
    /// Groups the provider's backup copies of a channel. MegaOTT names them
    ///   "AR| BEIN SPORTS 01 HD", "AR| BEIN SPORTS 01 HD [BK]", "AR| BEIN SPORTS 01 HD [BK1]"
    /// so a feed group is "same name once the [BK..] tag is removed". Order: Main, BK, BK1, BK2, ...
    /// </summary>
    public static class FeedMatcher
    {
        private static readonly Regex BracketTag = new(@"[\[\(]\s*(?<t>BKP|BK|BACK\s*UP)\s*(?<n>\d*)\s*[\]\)]",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex TrailingTag = new(@"\s+(?<t>BK)\s*(?<n>\d*)\s*$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled);
        private static readonly Regex Pipe = new(@"\s*\|\s*", RegexOptions.Compiled);

        public readonly record struct FeedName(string Key, string Label, int Rank);

        public static FeedName Parse(string name)
        {
            name ??= "";
            var m = BracketTag.Match(name);
            if (!m.Success) m = TrailingTag.Match(name);
            var baseName = m.Success ? name.Remove(m.Index, m.Length) : name;
            var key = Pipe.Replace(Spaces.Replace(baseName, " ").Trim(), "|").ToUpperInvariant();
            if (!m.Success) return new FeedName(key, "Main", 0);
            var n = m.Groups["n"].Value;
            var num = int.TryParse(n, out var v) ? v : 0;
            return new FeedName(key, "BK" + n, 1 + num);
        }

        /// <summary>
        /// All feeds of <paramref name="chosen"/>'s channel among <paramref name="candidates"/>: the chosen one first
        /// (the user picked it on purpose), then the others in Main, BK, BK1, ... order.
        /// </summary>
        public static List<(T Item, FeedName Feed)> FeedsFor<T>(T chosen, IEnumerable<T> candidates, Func<T, string> name, Func<T, string> id)
        {
            var me = Parse(name(chosen));
            var chosenId = id(chosen);
            var others = candidates
                .Where(c => id(c) != chosenId)
                .Select(c => (Item: c, Feed: Parse(name(c))))
                .Where(x => x.Feed.Key == me.Key && x.Feed.Key.Length > 0)
                .GroupBy(x => id(x.Item)).Select(g => g.First())
                .OrderBy(x => x.Feed.Rank);
            var list = new List<(T, FeedName)> { (chosen, me) };
            list.AddRange(others);
            return list;
        }
    }
}
