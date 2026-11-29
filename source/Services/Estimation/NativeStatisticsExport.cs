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
            "Game", "Platform", "Origin", "List", "Group", "GroupKind", "Achievements",
            "Bronze", "Silver", "Gold", "TrophyPoints", "Gamerscore", "HasPlatinum"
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

            var baseRows = rows.Where(r => !CalibrationProfile.IsExtraCategory(r.CategoryKind)).ToList();
            var packs = rows
                .Where(r => CalibrationProfile.IsExtraCategory(r.CategoryKind))
                .GroupBy(r => string.IsNullOrWhiteSpace(r.Category) ? "(pack)" : r.Category, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (baseRows.Count > 0) yield return Line(record, "Base", "Base", baseRows);
            foreach (var pack in packs) yield return Line(record, pack.Key, KindOf(pack.First().CategoryKind), pack.ToList());
            if (packs.Count > 0) yield return Line(record, "Total", "Total", rows);
        }

        private static string Line(NativeListRecord record, string group, string kind, List<NativeSourceRow> rows)
        {
            var trophy = record.Platform == NativePlatform.PlayStation;
            var bronze = rows.Count(r => Is(r, "bronze"));
            var silver = rows.Count(r => Is(r, "silver"));
            var gold = rows.Count(r => Is(r, "gold"));

            var cells = new[]
            {
                record.Title, record.Platform.ToString(), record.Origin, record.ListName, group, kind,
                rows.Count.ToString(CultureInfo.InvariantCulture),
                trophy ? bronze.ToString(CultureInfo.InvariantCulture) : string.Empty,
                trophy ? silver.ToString(CultureInfo.InvariantCulture) : string.Empty,
                trophy ? gold.ToString(CultureInfo.InvariantCulture) : string.Empty,
                trophy ? (bronze * TrophyGradeEstimator.BronzePoints + silver * TrophyGradeEstimator.SilverPoints + gold * TrophyGradeEstimator.GoldPoints).ToString(CultureInfo.InvariantCulture) : string.Empty,
                trophy ? string.Empty : rows.Sum(r => r.Points ?? 0).ToString(CultureInfo.InvariantCulture),
                trophy ? (record.HasPlatinumRow ? "yes" : "no") : string.Empty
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
