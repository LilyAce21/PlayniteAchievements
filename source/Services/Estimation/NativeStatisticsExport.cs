using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace PlayniteAchievements.Services.Estimation
{
    /// <summary>
    /// Turns the user's complete native PlayStation and Xbox lists into a CSV for studying how developers budget
    /// them: one row per base list and per DLC or update pack, plus a total row for a list that has packs. The
    /// file is written to a place the user picks and is never sent anywhere; it holds game titles, so it is for
    /// the user's own eyes.
    /// </summary>
    public static class NativeStatisticsExport
    {
        public static readonly string[] Columns =
        {
            "Game", "Platform", "Origin", "List", "Group", "GroupKind", "GroupSource", "Achievements",
            "Bronze", "Silver", "Gold", "TrophyPoints", "Gamerscore", "HasPlatinum", "ListStatus"
        };

        public static string BuildCsv(IEnumerable<NativeListRecord> records)
        {
            var sb = new StringBuilder();
            sb.Append(string.Join(",", Columns)).Append("\r\n");

            foreach (var record in (records ?? Enumerable.Empty<NativeListRecord>())
                .OrderBy(r => r.Title ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Platform)
                .ThenBy(r => r.ListName ?? string.Empty, StringComparer.OrdinalIgnoreCase))
            {
                foreach (var line in Lines(record)) sb.Append(line).Append("\r\n");
            }

            return sb.ToString();
        }

        public static readonly string[] AchievementColumns =
        {
            "Game", "Platform", "Origin", "List", "Group", "GroupKind", "Achievement", "Description", "Hidden", "Tags", "TrophyType", "Gamerscore", "ListStatus"
        };

        /// <summary>
        /// One row per native achievement: its title, description, hidden flag and tags next to the grade or Gamerscore
        /// the developer gave it, so how endings, collectables, post-game content and so on are valued can be studied.
        /// Written to the user's own file, never sent anywhere. Platinum rows are left out (PA makes them).
        /// </summary>
        public static string BuildAchievementsCsv(IEnumerable<NativeListRecord> records)
        {
            var sb = new StringBuilder();
            sb.Append(string.Join(",", AchievementColumns)).Append("\r\n");

            // Two library entries of one game can hold the same list; each achievement is written once.
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var record in (records ?? Enumerable.Empty<NativeListRecord>())
                .OrderBy(r => r.Title ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Platform)
                .ThenBy(r => r.ListName ?? string.Empty, StringComparer.OrdinalIgnoreCase))
            {
                var signature = (int)record.Platform + "|" + (record.Title ?? string.Empty).Trim().ToLowerInvariant() + "|" + (record.ListName ?? string.Empty) + "|" +
                                string.Join(";", (record.Rows ?? new List<NativeSourceRow>()).Select(r => (r.Name ?? r.ApiName) + ":" + r.TrophyType + ":" + r.Points).OrderBy(x => x, StringComparer.Ordinal));
                if (!string.IsNullOrWhiteSpace(record.Title) && !seen.Add(signature)) continue;

                var trophy = record.Platform == NativePlatform.PlayStation;
                foreach (var row in record.Rows ?? new List<NativeSourceRow>())
                {
                    if (trophy && NativeListRecord.IsPlatinum(row.TrophyType)) continue;

                    var extra = CalibrationProfile.IsExtraCategory(row.CategoryKind);
                    var cells = new[]
                    {
                        record.Title, record.Platform.ToString(), record.Origin, record.ListName,
                        extra ? (string.IsNullOrWhiteSpace(row.Category) ? "(pack)" : row.Category) : "Base",
                        extra ? KindOf(row.CategoryKind) : "Base",
                        row.Name, row.Description,
                        row.Hidden ? "yes" : "no",
                        string.Join("; ", row.Tags ?? new List<string>()),
                        trophy ? row.TrophyType : string.Empty,
                        trophy ? string.Empty : (row.Points?.ToString(CultureInfo.InvariantCulture) ?? string.Empty),
                        record.Partial ? "Partial (" + record.OmittedRows + " without a value left out)" : "Complete"
                    };
                    sb.Append(string.Join(",", cells.Select(Escape))).Append("\r\n");
                }
            }

            return sb.ToString();
        }

        /// <summary>The lists that could not be used, one per row, with the reason.</summary>
        public static string BuildSkippedCsv(IEnumerable<NativeListSkip> skipped)
        {
            var sb = new StringBuilder();
            sb.Append("Game,Platform,Origin,Rows,Reason\r\n");
            foreach (var skip in (skipped ?? Enumerable.Empty<NativeListSkip>())
                .OrderBy(s => s.Reason ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ThenBy(s => s.Title ?? string.Empty, StringComparer.OrdinalIgnoreCase))
            {
                sb.Append(string.Join(",", new[]
                {
                    Escape(skip.Title), skip.Platform.ToString(), Escape(skip.Origin),
                    skip.Rows.ToString(CultureInfo.InvariantCulture), Escape(skip.Reason)
                })).Append("\r\n");
            }

            return sb.ToString();
        }

        private static IEnumerable<string> Lines(NativeListRecord record)
        {
            var rows = record.Platform == NativePlatform.PlayStation
                ? record.Rows.Where(r => !NativeListRecord.IsPlatinum(r.TrophyType)).ToList()
                : record.Rows;

            // The grouping the platform or the source itself uses: a PSN trophy group, or an Exophase pack. Xbox's own
            // lists have no groups, so a native Xbox list is one block however a metadata source files its rows.
            var source = string.Equals(record.Origin, "Native", StringComparison.OrdinalIgnoreCase) ? "Platform" : "Exophase";
            var baseRows = rows.Where(r => !CalibrationProfile.IsExtraCategory(r.CategoryKind)).ToList();
            var packs = rows
                .Where(r => CalibrationProfile.IsExtraCategory(r.CategoryKind))
                .GroupBy(r => string.IsNullOrWhiteSpace(r.Category) ? "(pack)" : r.Category, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (baseRows.Count > 0) yield return Line(record, "Base", "Base", source, baseRows);
            foreach (var pack in packs) yield return Line(record, pack.Key, KindOf(pack.First().CategoryKind), source, pack.ToList());
            if (packs.Count > 0) yield return Line(record, "Total", "Total", source, rows);

            // Where the app shows a different grouping (a metadata source such as SteamHunters filed rows under a pack
            // or update the platform does not have), it is listed too, labelled, for comparison. Never used for statistics.
            if (rows.Any(r => r.DisplayedCategory != null || r.DisplayedCategoryKind != null))
            {
                string Cat(NativeSourceRow r) => r.DisplayedCategory != null || r.DisplayedCategoryKind != null ? r.DisplayedCategory : r.Category;
                string Kind(NativeSourceRow r) => r.DisplayedCategory != null || r.DisplayedCategoryKind != null ? r.DisplayedCategoryKind : r.CategoryKind;

                var shownBase = rows.Where(r => !CalibrationProfile.IsExtraCategory(Kind(r))).ToList();
                var shownPacks = rows
                    .Where(r => CalibrationProfile.IsExtraCategory(Kind(r)))
                    .GroupBy(r => string.IsNullOrWhiteSpace(Cat(r)) ? "(pack)" : Cat(r), StringComparer.OrdinalIgnoreCase)
                    .ToList();

                const string shown = "Shown in app (metadata source)";
                if (shownBase.Count > 0) yield return Line(record, "Base", "Base", shown, shownBase);
                foreach (var pack in shownPacks) yield return Line(record, pack.Key, KindOf(Kind(pack.First())), shown, pack.ToList());
            }
        }

        private static string Line(NativeListRecord record, string group, string kind, string groupSource, List<NativeSourceRow> rows)
        {
            var trophy = record.Platform == NativePlatform.PlayStation;
            var bronze = rows.Count(r => Is(r, "bronze"));
            var silver = rows.Count(r => Is(r, "silver"));
            var gold = rows.Count(r => Is(r, "gold"));

            var cells = new[]
            {
                record.Title, record.Platform.ToString(), record.Origin, record.ListName, group, kind, groupSource,
                rows.Count.ToString(CultureInfo.InvariantCulture),
                trophy ? bronze.ToString(CultureInfo.InvariantCulture) : string.Empty,
                trophy ? silver.ToString(CultureInfo.InvariantCulture) : string.Empty,
                trophy ? gold.ToString(CultureInfo.InvariantCulture) : string.Empty,
                trophy ? (bronze * TrophyGradeEstimator.BronzePoints + silver * TrophyGradeEstimator.SilverPoints + gold * TrophyGradeEstimator.GoldPoints).ToString(CultureInfo.InvariantCulture) : string.Empty,
                trophy ? string.Empty : rows.Sum(r => r.Points ?? 0).ToString(CultureInfo.InvariantCulture),
                trophy ? (record.HasPlatinumRow ? "yes" : "no") : string.Empty,
                // A partial list has values for only some of the game's achievements, so its totals are not a developer's
                // budget. Keep it out of any total-based statistic; its grades and values per achievement are still real.
                record.Partial ? "Partial (" + record.OmittedRows + " without a value left out)" : "Complete"
            };

            return string.Join(",", cells.Select(Escape));
        }

        private static bool Is(NativeSourceRow row, string grade) =>
            string.Equals((row.TrophyType ?? string.Empty).Trim(), grade, StringComparison.OrdinalIgnoreCase);

        private static string KindOf(string categoryKind)
        {
            var kind = (categoryKind ?? string.Empty).ToLowerInvariant();
            return kind.Contains("update") ? "Update" : "DLC";
        }

        private static string Escape(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            // Guard against spreadsheet formula injection from a game or pack name.
            if ("=+-@".IndexOf(value[0]) >= 0) value = "'" + value;
            return value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
        }
    }
}
