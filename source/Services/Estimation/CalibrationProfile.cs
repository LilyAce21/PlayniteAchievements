using System;
using System.Collections.Generic;
using System.Linq;

namespace PlayniteAchievements.Services.Estimation
{
    /// <summary>One native PSN list from the user's library, reduced to its grades.</summary>
    public sealed class NativeTrophyList
    {
        public string GameTitle { get; set; }

        /// <summary>The non-platinum grades of the list, one per trophy.</summary>
        public IList<TrophyGrade> Grades { get; set; } = new List<TrophyGrade>();

        /// <summary>The grades of the trophies that sit in DLC or update categories (a subset of <see cref="Grades"/>).</summary>
        public IList<TrophyGrade> ExtraGrades { get; set; } = new List<TrophyGrade>();

        /// <summary>The same extra trophies split by pack (one entry per DLC or update category). Optional; used to learn pack budgets.</summary>
        public IList<IList<TrophyGrade>> Packs { get; set; } = new List<IList<TrophyGrade>>();

        /// <summary>True when the source list also has a platinum trophy.</summary>
        public bool HasPlatinum { get; set; }

        /// <summary>The base game's grades: every grade except the DLC and update ones.</summary>
        internal List<TrophyGrade> BaseGrades()
        {
            var remaining = Grades.ToList();
            foreach (var extra in ExtraGrades ?? new List<TrophyGrade>())
            {
                var index = remaining.IndexOf(extra);
                if (index >= 0) remaining.RemoveAt(index);
            }

            return remaining;
        }
    }

    public sealed class CalibrationBucket
    {
        public string SizeBucket { get; set; }
        public int MinSize { get; set; }
        public int MaxSize { get; set; }
        public int Lists { get; set; }
        public double BronzeShare { get; set; }
        public double SilverShare { get; set; }
        public double GoldShare { get; set; }
        public double AveragePoints { get; set; }
    }

    /// <summary>One real native list, anonymised: size and grade counts only, never a title.</summary>
    public sealed class NativeTrophyListStat
    {
        public int Size { get; set; }
        public int Bronze { get; set; }
        public int Silver { get; set; }
        public int Gold { get; set; }
        public int Points { get; set; }
    }

    /// <summary>How DLC and update packs share a game's trophy points, from native lists that have them.</summary>
    public sealed class ExtrasSplit
    {
        public int Lists { get; set; }

        /// <summary>Average share of a list's trophy points that sit in DLC or update categories.</summary>
        public double AveragePointShare { get; set; }

        /// <summary>Average share of a list's trophies that sit in DLC or update categories.</summary>
        public double AverageTrophyShare { get; set; }
    }

    /// <summary>One DLC or update pack from a native list: how many trophies and how many points.</summary>
    public sealed class PackStat
    {
        public int Size { get; set; }
        public int Points { get; set; }
    }

    public sealed class GamerscoreBucket
    {
        public string SizeBucket { get; set; }
        public int Lists { get; set; }
        public double AverageTotal { get; set; }
        public double MedianValue { get; set; }

        /// <summary>Average share of a list's achievements worth more than three times its average (the capstone spikes).</summary>
        public double SpikeShare { get; set; }
    }

    /// <summary>
    /// A compact summary of the user's own native lists, computed locally: grade mix and points by list
    /// size, how DLC and update packs split their points, Gamerscore by list size, and the closest real
    /// lists as anonymous examples. The request carries this summary instead of raw libraries: free-tier
    /// limits make raw dumps impractical, the model is unreliable at deriving statistics itself, and no
    /// game title from the user's library ever leaves the machine.
    /// </summary>
    public sealed class CalibrationProfile
    {
        private static readonly int[][] Buckets =
        {
            new[] { 1, 12 }, new[] { 13, 30 }, new[] { 31, 65 }, new[] { 66, 100 }, new[] { 101, int.MaxValue }
        };

        private static readonly int[][] GamerscoreBuckets =
        {
            new[] { 1, 25 }, new[] { 26, 50 }, new[] { 51, 100 }, new[] { 101, int.MaxValue }
        };

        /// <summary>Provider keys whose trophy type is a real PSN grade. Other providers reuse the field for their own tiers.</summary>
        private static readonly HashSet<string> PsnFamilyProviders =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "PSN", "RPCS3", "ShadPS4", "Vita3K" };

        private const int MinListSize = 3;

        public List<CalibrationBucket> Rows { get; } = new List<CalibrationBucket>();
        public List<NativeTrophyListStat> Lists { get; } = new List<NativeTrophyListStat>();
        public List<GamerscoreBucket> GamerscoreRows { get; } = new List<GamerscoreBucket>();
        public ExtrasSplit Extras { get; set; }

        /// <summary>The smallest base-game point total a list with a platinum can have (no platinum list in the library is under it).</summary>
        internal const int PlatinumClassMinPoints = 700;

        /// <summary>Lists needed before the band is fitted from the library.</summary>
        internal const int MinListsForBand = 8;

        /// <summary>Lists whose base game has no platinum trophy (tight budgets of about 300, not counted in the statistics).</summary>
        public int NoPlatinumLists { get; set; }

        /// <summary>Lists left out because their base total is too high to be one base game (unlabelled DLC mixed in).</summary>
        public int UnlabelledPackLists { get; set; }

        /// <summary>Gamerscore lists of 100 or fewer achievements left out because they add up to more than one base block's 1,000.</summary>
        public int UnlabelledGamerscoreLists { get; set; }

        /// <summary>The base lists the statistics and the band are built from: complete, with a platinum, no DLC mixed in.</summary>
        public int BaseListCount { get; set; }

        /// <summary>The bottom of the band the library's base lists fall in (10th percentile of their totals, to 15); null with too few lists.</summary>
        public int? BandLow { get; set; }

        /// <summary>The top of the band (90th percentile of the totals, to 15); null with too few lists.</summary>
        public int? BandTop { get; set; }

        /// <summary>Every DLC or update pack found: trophies and points.</summary>
        public List<PackStat> PackLists { get; } = new List<PackStat>();

        /// <summary>The usual points of a pack of 8 to 14 trophies (median, to 5); null with fewer than 5 such packs. Informational.</summary>
        public int? SuggestedPackBudget { get; set; }

        public bool IsEmpty => Rows.Count == 0 && GamerscoreRows.Count == 0 && Extras == null && NoPlatinumLists == 0;

        /// <summary>
        /// The top of the native budget band fitted from the user's own base lists (see <see cref="BandTop"/>);
        /// null when there are too few lists. It becomes the trophy budget setting.
        /// </summary>
        public int? SuggestedTrophyBudget => BandTop;

        /// <summary>The real lists closest in size to a list of <paramref name="size"/> trophies.</summary>
        public List<NativeTrophyListStat> ClosestLists(int size, int take = 3)
        {
            return Lists
                .OrderBy(l => Math.Abs(l.Size - size))
                .ThenBy(l => l.Size)
                .ThenBy(l => l.Points)
                .Take(Math.Max(0, take))
                .ToList();
        }

        public static CalibrationProfile Build(IEnumerable<NativeTrophyList> lists)
        {
            var profile = new CalibrationProfile();
            var usable = (lists ?? Enumerable.Empty<NativeTrophyList>())
                .Where(l => l?.Grades != null && l.Grades.Count > 0)
                .ToList();

            // Budget statistics describe a base game that has a platinum: a list without one has its own tight budget
            // (about 300), and a base total far above any real one has DLC mixed in with no pack label.
            var qualified = new List<List<TrophyGrade>>();
            foreach (var list in usable)
            {
                var baseGrades = list.BaseGrades();
                if (baseGrades.Count == 0) baseGrades = list.Grades.ToList();
                var points = baseGrades.Sum(g => PointsOf(g));

                if (!list.HasPlatinum && points < PlatinumClassMinPoints) { profile.NoPlatinumLists++; continue; }
                if (list.ExtraGrades.Count == 0 && points > Math.Max(1250, baseGrades.Count * TrophyGradeEstimator.BronzePoints * 1.35)) { profile.UnlabelledPackLists++; continue; }

                qualified.Add(baseGrades);
            }

            profile.BaseListCount = qualified.Count;

            foreach (var range in Buckets)
            {
                var inBucket = qualified.Where(q => q.Count >= range[0] && q.Count <= range[1]).ToList();
                if (inBucket.Count == 0) continue;

                profile.Rows.Add(new CalibrationBucket
                {
                    SizeBucket = range[1] == int.MaxValue ? range[0] + "+" : range[0] + "-" + range[1],
                    MinSize = range[0],
                    MaxSize = range[1],
                    Lists = inBucket.Count,
                    BronzeShare = Math.Round(inBucket.Average(q => Share(q, TrophyGrade.Bronze)), 3),
                    SilverShare = Math.Round(inBucket.Average(q => Share(q, TrophyGrade.Silver)), 3),
                    GoldShare = Math.Round(inBucket.Average(q => Share(q, TrophyGrade.Gold)), 3),
                    AveragePoints = Math.Round(inBucket.Average(q => q.Sum(g => PointsOf(g))), 0)
                });
            }

            foreach (var q in qualified)
            {
                profile.Lists.Add(new NativeTrophyListStat
                {
                    Size = q.Count,
                    Bronze = q.Count(g => g == TrophyGrade.Bronze),
                    Silver = q.Count(g => g == TrophyGrade.Silver),
                    Gold = q.Count(g => g == TrophyGrade.Gold),
                    Points = q.Sum(g => PointsOf(g))
                });
            }

            // The band: where the totals of real base lists of a usable size fall.
            var totals = profile.Lists.Where(l => l.Size >= 12).Select(l => l.Points).OrderBy(p => p).ToList();
            if (totals.Count >= MinListsForBand)
            {
                profile.BandLow = (int)(Math.Floor(Percentile(totals, 0.10) / 15.0) * 15);
                profile.BandTop = (int)(Math.Ceiling(Percentile(totals, 0.90) / 15.0) * 15);
            }

            var withExtras = usable.Where(l => l.ExtraGrades != null && l.ExtraGrades.Count > 0 && l.ExtraGrades.Count < l.Grades.Count).ToList();
            if (withExtras.Count > 0)
            {
                profile.Extras = new ExtrasSplit
                {
                    Lists = withExtras.Count,
                    AveragePointShare = Math.Round(withExtras.Average(l => l.ExtraGrades.Sum(g => PointsOf(g)) / (double)l.Grades.Sum(g => PointsOf(g))), 3),
                    AverageTrophyShare = Math.Round(withExtras.Average(l => l.ExtraGrades.Count / (double)l.Grades.Count), 3)
                };
            }

            foreach (var list in usable)
            {
                foreach (var pack in list.Packs ?? new List<IList<TrophyGrade>>())
                {
                    if (pack == null || pack.Count == 0) continue;
                    profile.PackLists.Add(new PackStat { Size = pack.Count, Points = pack.Sum(g => PointsOf(g)) });
                }
            }

            var typical = profile.PackLists.Where(p => p.Size >= 8 && p.Size <= 14).Select(p => p.Points).OrderBy(p => p).ToList();
            if (typical.Count >= 5) profile.SuggestedPackBudget = (int)(Math.Round(Percentile(typical, 0.5) / 5.0) * 5);

            return profile;
        }

        /// <summary>Nearest-rank percentile of a sorted list.</summary>
        private static double Percentile(List<int> sorted, double p)
        {
            var rank = (int)Math.Ceiling(p * sorted.Count);
            return sorted[Math.Max(0, Math.Min(sorted.Count - 1, rank - 1))];
        }

        /// <summary>
        /// Builds the profile from the user's games and from the whole native lists saved by metadata sources. A list
        /// counts only when it is complete (every non-platinum trophy has a grade, or every achievement has
        /// Gamerscore), so partial lists never skew the mix. Statistics see the full PlayStation or Xbox list of a game
        /// even where only some of its achievements matched, because the saved source lists are read as well.
        /// </summary>
        public static CalibrationProfile FromSources(IEnumerable<EstimationSourceGame> games, IEnumerable<NativeSourceList> sourceLists = null)
        {
            var records = DeduplicateRecords(NativeListCollector.Collect(games, sourceLists).Where(r => !r.Partial));
            var trophyLists = new List<NativeTrophyList>();
            var gamerscoreLists = new List<List<int>>();

            foreach (var record in records)
            {
                if (record.Platform == NativePlatform.PlayStation)
                {
                    var grades = new List<TrophyGrade>();
                    var extras = new List<TrophyGrade>();
                    var packs = new Dictionary<string, List<TrophyGrade>>(StringComparer.OrdinalIgnoreCase);
                    foreach (var row in record.Rows.Where(r => !NativeListRecord.IsPlatinum(r.TrophyType)))
                    {
                        EstimationPlanner.TryParseGrade(row.TrophyType, out var grade);
                        grades.Add(grade);
                        if (!IsExtraCategory(row.CategoryKind)) continue;

                        extras.Add(grade);
                        var name = string.IsNullOrWhiteSpace(row.Category) ? "(pack)" : row.Category;
                        if (!packs.TryGetValue(name, out var pack)) packs[name] = pack = new List<TrophyGrade>();
                        pack.Add(grade);
                    }

                    trophyLists.Add(new NativeTrophyList
                    {
                        GameTitle = record.Title, Grades = grades, ExtraGrades = extras,
                        Packs = packs.Values.Select(p => (IList<TrophyGrade>)p).ToList(),
                        HasPlatinum = record.HasPlatinumRow
                    });
                }
                else
                {
                    gamerscoreLists.Add(record.Rows.Select(r => r.Points.Value).ToList());
                }
            }

            var profile = Build(trophyLists);
            AddGamerscore(profile, gamerscoreLists);
            return profile;
        }

        /// <summary>
        /// Two library entries of the same game (an edition, a duplicate import) can point at one identical native list.
        /// Counting both would double its weight in every statistic, so identical lists (same platform, title, size and
        /// the same grade or Gamerscore on every row) count once. The export still shows both entries.
        /// </summary>
        internal static List<NativeListRecord> DeduplicateRecords(IEnumerable<NativeListRecord> records)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var result = new List<NativeListRecord>();
            foreach (var record in records ?? Enumerable.Empty<NativeListRecord>())
            {
                if (record == null) continue;
                if (string.IsNullOrWhiteSpace(record.Title)) { result.Add(record); continue; } // no title, so no way to tell a duplicate
                var rows = (record.Rows ?? new List<NativeSourceRow>())
                    .Select(r => (r.Category ?? string.Empty) + ":" + (r.TrophyType ?? string.Empty) + ":" + (r.Points?.ToString() ?? string.Empty))
                    .OrderBy(x => x, StringComparer.Ordinal);
                var key = (int)record.Platform + "|" + (record.Title ?? string.Empty).Trim().ToLowerInvariant() + "|" + string.Join(";", rows);
                if (seen.Add(key)) result.Add(record);
            }

            return result;
        }

        private static void AddGamerscore(CalibrationProfile profile, List<List<int>> allLists)
        {
            // A base game is at most 1,000 G in up to 100 achievements. A list that size adding up to more has DLC mixed
            // in with no label (older Xbox 360 lists, for one), so it says nothing about how a base block is spread.
            var lists = allLists.Where(l => l.Count > 100 || l.Sum() <= 1000).ToList();
            profile.UnlabelledGamerscoreLists = allLists.Count - lists.Count;

            foreach (var range in GamerscoreBuckets)
            {
                var inBucket = lists.Where(l => l.Count >= range[0] && l.Count <= range[1]).ToList();
                if (inBucket.Count == 0) continue;

                profile.GamerscoreRows.Add(new GamerscoreBucket
                {
                    SizeBucket = range[1] == int.MaxValue ? range[0] + "+" : range[0] + "-" + range[1],
                    Lists = inBucket.Count,
                    AverageTotal = Math.Round(inBucket.Average(l => (double)l.Sum()), 0),
                    MedianValue = Math.Round(inBucket.Average(l => Median(l)), 1),
                    SpikeShare = Math.Round(inBucket.Average(l =>
                    {
                        var mean = l.Average();
                        return l.Count(v => v > 3 * mean) / (double)l.Count;
                    }), 3)
                });
            }
        }

        private static double Median(List<int> values)
        {
            var sorted = values.OrderBy(v => v).ToList();
            var mid = sorted.Count / 2;
            return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2.0;
        }

        internal static bool IsExtraCategory(string kind)
        {
            var value = (kind ?? string.Empty).ToLowerInvariant();
            return value.Contains("dlc") || value.Contains("update");
        }

        private static double Share(IList<TrophyGrade> grades, TrophyGrade grade) =>
            grades.Count(g => g == grade) / (double)grades.Count;

        private static int PointsOf(TrophyGrade grade) =>
            grade == TrophyGrade.Gold ? TrophyGradeEstimator.GoldPoints :
            grade == TrophyGrade.Silver ? TrophyGradeEstimator.SilverPoints :
            TrophyGradeEstimator.BronzePoints;
    }
}
