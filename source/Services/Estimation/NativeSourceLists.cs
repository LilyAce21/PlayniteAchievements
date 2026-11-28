using System;
using System.Collections.Generic;
using System.Linq;

namespace PlayniteAchievements.Services.Estimation
{
    public enum NativePlatform
    {
        PlayStation,
        Xbox
    }

    /// <summary>One row of a native list: the developer's own grade or Gamerscore for one achievement.</summary>
    public sealed class NativeSourceRow
    {
        public string ApiName { get; set; }

        /// <summary>bronze, silver, gold or platinum; null when the source carries no grade.</summary>
        public string TrophyType { get; set; }

        public int? Points { get; set; }

        /// <summary>The pack or category the row sits in (a DLC pack's name); null for none.</summary>
        public string Category { get; set; }

        public string CategoryKind { get; set; }
    }

    /// <summary>One saved list from a metadata source (Exophase's PlayStation or Xbox page) for a game.</summary>
    public sealed class NativeSourceList
    {
        public Guid GameId { get; set; }

        /// <summary>The metadata source's key: "PlayStation" or "Xbox".</summary>
        public string SourceKey { get; set; }

        /// <summary>The list's name when a link names several lists; null otherwise.</summary>
        public string ListName { get; set; }

        public List<NativeSourceRow> Rows { get; set; } = new List<NativeSourceRow>();
    }

    /// <summary>
    /// Optionally implemented by a host that can also read the whole native lists saved by metadata sources, so
    /// statistics see a game's full PlayStation or Xbox list even where only some of its achievements matched.
    /// </summary>
    public interface IEstimationStatisticsHost
    {
        IReadOnlyList<NativeSourceList> LoadSourceLists();
    }

    /// <summary>One complete native list of one platform for one game: the unit calibration and the export work on.</summary>
    public sealed class NativeListRecord
    {
        public Guid GameId { get; set; }
        public string Title { get; set; }
        public NativePlatform Platform { get; set; }

        /// <summary>"Native" (the game's own provider) or "Exophase" (a metadata source's whole list).</summary>
        public string Origin { get; set; }

        public string ListName { get; set; }
        public List<NativeSourceRow> Rows { get; set; } = new List<NativeSourceRow>();

        public bool HasPlatinumRow => Rows.Any(r => IsPlatinum(r.TrophyType));

        internal static bool IsPlatinum(string type) =>
            string.Equals((type ?? string.Empty).Trim(), "platinum", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Gathers the user's complete native PlayStation and Xbox lists from every place PA holds them: a game's own
    /// PSN or Xbox provider, and the whole lists saved by the Exophase sources. A list counts only when it is
    /// complete (every non-platinum row has a grade, or every row has Gamerscore), so partial lists never skew a
    /// statistic. A game's own native list wins over a saved source list for the same platform.
    /// </summary>
    public static class NativeListCollector
    {
        private const int MinListSize = 3;

        private static readonly HashSet<string> PsnFamilyProviders =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "PSN", "RPCS3", "ShadPS4", "Vita3K" };

        public static List<NativeListRecord> Collect(IEnumerable<EstimationSourceGame> games, IEnumerable<NativeSourceList> sourceLists = null)
        {
            var result = new List<NativeListRecord>();
            var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var titles = new Dictionary<Guid, string>();

            // A source's whole saved list beats the game's own rows decorated from it: those rows are the other
            // platform's list, so they miss every trophy that did not match and carry that list's categories.
            var saved = (sourceLists ?? Enumerable.Empty<NativeSourceList>()).Where(l => l?.Rows != null).ToList();
            bool HasSavedList(Guid game, NativePlatform platform) => saved.Any(l =>
                l.GameId == game && SourcePlatform(l.SourceKey) == (NativePlatform?)platform &&
                (platform == NativePlatform.PlayStation ? IsCompleteTrophyList(l.Rows) : IsCompleteGamerscoreList(l.Rows)));

            foreach (var game in games ?? Enumerable.Empty<EstimationSourceGame>())
            {
                if (game?.Achievements == null) continue;
                if (game.PlayniteGameId != Guid.Empty) titles[game.PlayniteGameId] = game.Title;

                var rows = game.Achievements
                    .Where(a => a != null)
                    .Select(a => new NativeSourceRow
                    {
                        ApiName = a.ApiName,
                        TrophyType = a.NativeTrophyType,
                        Points = a.NativePoints,
                        Category = a.Category,
                        CategoryKind = a.CategoryKind
                    })
                    .ToList();

                var ownPsn = !string.IsNullOrWhiteSpace(game.ProviderKey) && PsnFamilyProviders.Contains(game.ProviderKey);
                if ((ownPsn || (game.TrophiesFromPlayStationMetadata && !HasSavedList(game.PlayniteGameId, NativePlatform.PlayStation))) && IsCompleteTrophyList(rows))
                {
                    result.Add(new NativeListRecord
                    {
                        GameId = game.PlayniteGameId, Title = game.Title, Platform = NativePlatform.PlayStation,
                        Origin = ownPsn ? "Native" : "Exophase", Rows = rows
                    });
                    covered.Add(Key(game.PlayniteGameId, NativePlatform.PlayStation, null));
                }

                if ((game.PointsAreGamerscore || (game.PointsFromXboxMetadata && !HasSavedList(game.PlayniteGameId, NativePlatform.Xbox))) && IsCompleteGamerscoreList(rows.Where(r => !NativeListRecord.IsPlatinum(r.TrophyType)).ToList()))
                {
                    result.Add(new NativeListRecord
                    {
                        GameId = game.PlayniteGameId, Title = game.Title, Platform = NativePlatform.Xbox,
                        Origin = game.PointsAreGamerscore ? "Native" : "Exophase",
                        Rows = rows.Where(r => !NativeListRecord.IsPlatinum(r.TrophyType)).ToList()
                    });
                    covered.Add(Key(game.PlayniteGameId, NativePlatform.Xbox, null));
                }
            }

            foreach (var list in saved)
            {
                var found = SourcePlatform(list.SourceKey);
                if (!found.HasValue) continue;
                var platform = found.Value;

                // A game's own provider list, or a complete list already taken from the game's rows, wins.
                if (covered.Contains(Key(list.GameId, platform, null))) continue;

                var ok = platform == NativePlatform.PlayStation ? IsCompleteTrophyList(list.Rows) : IsCompleteGamerscoreList(list.Rows);
                if (!ok) continue;

                titles.TryGetValue(list.GameId, out var title);
                result.Add(new NativeListRecord
                {
                    GameId = list.GameId, Title = title, Platform = platform, Origin = "Exophase",
                    ListName = list.ListName, Rows = list.Rows
                });
            }

            return result;
        }

        private static NativePlatform? SourcePlatform(string sourceKey)
        {
            if (string.Equals(sourceKey, "PlayStation", StringComparison.OrdinalIgnoreCase)) return NativePlatform.PlayStation;
            if (string.Equals(sourceKey, "Xbox", StringComparison.OrdinalIgnoreCase)) return NativePlatform.Xbox;
            return null;
        }

        internal static bool IsCompleteTrophyList(IList<NativeSourceRow> rows)
        {
            var nonPlatinum = (rows ?? new List<NativeSourceRow>()).Where(r => r != null && !NativeListRecord.IsPlatinum(r.TrophyType)).ToList();
            return nonPlatinum.Count >= MinListSize && nonPlatinum.All(r => EstimationPlanner.TryParseGrade(r.TrophyType, out _));
        }

        internal static bool IsCompleteGamerscoreList(IList<NativeSourceRow> rows)
        {
            var all = (rows ?? new List<NativeSourceRow>()).Where(r => r != null).ToList();
            return all.Count >= MinListSize && all.All(r => r.Points.HasValue && r.Points.Value > 0);
        }

        private static string Key(Guid game, NativePlatform platform, string list) => game + "|" + platform + "|" + (list ?? string.Empty);
    }
}
