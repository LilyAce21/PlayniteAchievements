using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PlayniteAchievements.Services.Estimation
{
    public enum BlindTestMode { HideTrophies, HideGamerscore, HideBoth }

    public sealed class BlindTestResult
    {
        public EstimationRunResult Run { get; set; }
        public string Csv { get; set; }
        public int TrophiesCompared { get; set; }
        public int TrophiesMatched { get; set; }
        public int PointsCompared { get; set; }
        public int PointsMatched { get; set; }
        public double PointsMeanError { get; set; }
    }

    /// <summary>
    /// Runs the estimator on a copy of a game whose real values are hidden, and compares the two.
    /// Nothing here writes to the achievement cache: the result is only text for a file.
    /// </summary>
    public static class BlindTest
    {
        /// <summary>Calibration from the library without the tested game, including other entries with the same title.</summary>
        public static CalibrationProfile Calibration(IEstimationHost host, EstimationSourceGame tested, IList<EstimationSourceGame> library)
        {
            var title = Key(tested.Title);
            var excluded = new HashSet<Guid> { tested.PlayniteGameId };
            var sources = new List<EstimationSourceGame>();
            foreach (var source in library)
            {
                if (source.PlayniteGameId == tested.PlayniteGameId || (title.Length > 0 && Key(source.Title) == title)) excluded.Add(source.PlayniteGameId);
                else sources.Add(source);
            }

            var lists = (host as IEstimationStatisticsHost)?.LoadSourceLists()?.Where(l => !excluded.Contains(l.GameId)).ToList();
            var profile = CalibrationProfile.FromSources(sources, lists);
            return profile.IsEmpty ? null : profile;
        }

        /// <summary>
        /// Whether a game can be compared in this mode. Hiding one side needs real values on both: the hidden side to
        /// compare with, and the other for the estimator to work from. Checked first so no requests are wasted.
        /// </summary>
        public static bool CanTest(EstimationSourceGame game, BlindTestMode mode)
        {
            if (game?.Achievements == null || game.Achievements.Count == 0) return false;

            var trophies = game.Achievements.Any(a => a != null && !IsPlatinum(a) && !string.IsNullOrWhiteSpace(a.NativeTrophyType));
            var points = (game.PointsAreGamerscore || game.PointsFromXboxMetadata) && game.Achievements.Any(a => a?.NativePoints > 0);
            return mode == BlindTestMode.HideBoth ? trophies || points : trophies && points;
        }

        public static async Task<BlindTestResult> RunAsync(
            EstimationSourceGame real,
            IEstimationLlmClient client,
            EstimationRunOptions options,
            BlindTestMode mode,
            CancellationToken cancellationToken)
        {
            var hideTrophies = mode != BlindTestMode.HideGamerscore;
            var hidePoints = mode != BlindTestMode.HideTrophies;
            var copy = Hide(real, hideTrophies, hidePoints);

            var filter = options.EvidenceSource == null ? null : new ValueFilteringEvidenceSource(options.EvidenceSource);
            options.EvidenceSource = filter;
            options.Regenerate = true;
            options.OnlyRegenerateWithNewEvidence = false;
            options.GenerateTrophies = hideTrophies;
            options.GenerateGamerscore = hidePoints;

            // Research is saved under the test's own id and reused by later tests, the same way normal runs reuse theirs.
            var run = await EstimationRunner.RunAsync(copy, client, options, cancellationToken).ConfigureAwait(false);

            var result = new BlindTestResult { Run = run };
            Compare(result, real, run, filter?.Notes, mode);
            return result;
        }

        /// <summary>Where a game's test research is saved: fixed per game, and never the id normal research uses.</summary>
        public static Guid ResearchId(Guid gameId)
        {
            using (var md5 = System.Security.Cryptography.MD5.Create())
            {
                return new Guid(md5.ComputeHash(Encoding.UTF8.GetBytes("blind-test:" + gameId.ToString("N"))));
            }
        }

        public static EstimationSourceGame Hide(EstimationSourceGame real, bool trophies, bool points)
        {
            var copy = new EstimationSourceGame
            {
                PlayniteGameId = ResearchId(real.PlayniteGameId),
                Title = real.Title,
                ReleaseYear = real.ReleaseYear,
                Genre = real.Genre,
                ProviderKey = real.ProviderKey,
                PointsAreGamerscore = real.PointsAreGamerscore,
                PointsFromXboxMetadata = real.PointsFromXboxMetadata,
                TrophiesFromPlayStationMetadata = real.TrophiesFromPlayStationMetadata
            };

            foreach (var a in real.Achievements.Where(a => a != null && !IsPlatinum(a)))
            {
                copy.Achievements.Add(new EstimationSourceAchievement
                {
                    ApiName = a.ApiName,
                    DisplayName = a.DisplayName,
                    Description = a.Description,
                    IsHidden = a.IsHidden,
                    Category = a.Category,
                    Tags = a.Tags,
                    CategoryKind = a.CategoryKind,
                    PlatformCategoryKnown = a.PlatformCategoryKnown,
                    PlatformCategory = a.PlatformCategory,
                    PlatformCategoryKind = a.PlatformCategoryKind,
                    RarityPercent = a.RarityPercent,
                    NativeTrophyType = trophies ? null : a.NativeTrophyType,
                    NativePoints = points ? null : a.NativePoints
                });
            }

            return copy;
        }

        private static bool IsPlatinum(EstimationSourceAchievement a) =>
            string.Equals(a.NativeTrophyType?.Trim(), "platinum", StringComparison.OrdinalIgnoreCase);

        private static readonly Regex Grades = new Regex(@"\b(bronze|silver|gold)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex Scores = new Regex(
            @"\b\d{1,4}\s*(G\b|GS\b|(?i:gamerscore))|(?i:gamerscore)\s*(?i:value|of|worth)?\s*[:=\-]?\s*\d{1,4}\b|[\(\[]\s*\d{1,3}\s*(?i:points?|pts)?\s*[\)\]]|\b\d{1,3}\s*(?i:points?|pts)\b",
            RegexOptions.CultureInvariant);

        /// <summary>Removes trophy grades and score values from research text. Difficulty, time and how-to text stay.</summary>
        public static string Scrub(string text) =>
            string.IsNullOrEmpty(text) ? text : Scores.Replace(Grades.Replace(text, "[hidden]"), "[hidden]");

        private sealed class ValueFilteringEvidenceSource : IEvidenceSource
        {
            private readonly IEvidenceSource _inner;
            public Dictionary<string, string> Notes { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public ValueFilteringEvidenceSource(IEvidenceSource inner) { _inner = inner; }

            public async Task<EvidenceResult> GatherAsync(EstimationGameContext context, IDictionary<string, string> cachedNotes,
                ISet<string> cachedMisses, CancellationToken cancellationToken)
            {
                var result = await _inner.GatherAsync(context, cachedNotes, cachedMisses, cancellationToken).ConfigureAwait(false);
                foreach (var key in result.NotesByApiName.Keys.ToList())
                {
                    result.NotesByApiName[key] = Scrub(result.NotesByApiName[key]);
                    Notes[key] = result.NotesByApiName[key];
                }

                result.GameNotes = Scrub(result.GameNotes);
                return result;
            }
        }

        private static void Compare(BlindTestResult result, EstimationSourceGame real, EstimationRunResult run,
            IDictionary<string, string> notes, BlindTestMode mode)
        {
            var rows = run.Rows.ToDictionary(r => r.ApiName, StringComparer.OrdinalIgnoreCase);
            var realPointsAreGamerscore = real.PointsAreGamerscore || real.PointsFromXboxMetadata;
            var totalError = 0.0;
            var csv = new StringBuilder();
            csv.AppendLine("Game,Hidden,Achievement,Description,RealTrophy,EstimatedTrophy,TrophyResult,RealGamerscore,EstimatedGamerscore,GamerscoreDifference,TrophyReason,GamerscoreReason,ResearchNotes,Rarity,Difficulty,Type,Phase,Score,Category");
            var scores = (run.Scoring?.Scores ?? new List<AchievementScore>())
                .GroupBy(s => s.ApiName ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            foreach (var a in real.Achievements.Where(a => a != null && !IsPlatinum(a)))
            {
                rows.TryGetValue(a.ApiName ?? string.Empty, out var row);
                var realGrade = mode == BlindTestMode.HideGamerscore ? null : a.NativeTrophyType?.Trim().ToLowerInvariant();
                var realPoints = mode == BlindTestMode.HideTrophies || !realPointsAreGamerscore ? null : a.NativePoints;
                var grade = row?.TrophyType;
                var points = row?.Points;

                var trophyResult = string.Empty;
                if (!string.IsNullOrEmpty(realGrade) && !string.IsNullOrEmpty(grade))
                {
                    result.TrophiesCompared++;
                    var same = string.Equals(realGrade, grade, StringComparison.OrdinalIgnoreCase);
                    if (same) result.TrophiesMatched++;
                    trophyResult = same ? "match" : "miss";
                }

                int? difference = null;
                if (realPoints > 0 && points.HasValue)
                {
                    difference = points.Value - realPoints.Value;
                    result.PointsCompared++;
                    if (difference == 0) result.PointsMatched++;
                    totalError += Math.Abs(difference.Value);
                }

                string note = null;
                notes?.TryGetValue(a.ApiName ?? string.Empty, out note);
                scores.TryGetValue(a.ApiName ?? string.Empty, out var score);
                csv.AppendLine(string.Join(",", new[]
                {
                    Cell(real.Title), Cell(mode.ToString()), Cell(a.DisplayName), Cell(a.Description), Cell(realGrade), Cell(grade),
                    Cell(trophyResult), Number(realPoints), Number(points), Number(difference),
                    Cell(row?.TrophyReason), Cell(row?.PointsReason), Cell(note),
                    a.RarityPercent?.ToString("0.##", CultureInfo.InvariantCulture) ?? string.Empty,
                    Number(score?.Difficulty), Cell(score?.Kind.ToString()), Cell(score?.Phase.ToString()),
                    score == null ? string.Empty : ValueScoring.Raw(score).ToString("0.###", CultureInfo.InvariantCulture),
                    Cell(a.Category)
                }));
            }

            result.PointsMeanError = result.PointsCompared > 0 ? totalError / result.PointsCompared : 0.0;
            result.Csv = csv.ToString();
        }

        private static string Number(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;

        /// <summary>A quoted CSV cell. Web text that a spreadsheet would read as a formula is prefixed with an apostrophe.</summary>
        private static string Cell(string value)
        {
            value = value ?? string.Empty;
            if (value.Length > 0 && "=+-@".IndexOf(value[0]) >= 0) value = "'" + value;
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }

        private static string Key(string title) =>
            new string((title ?? string.Empty).Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
    }
}
