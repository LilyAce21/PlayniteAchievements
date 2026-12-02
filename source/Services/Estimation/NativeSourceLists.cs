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

        /// <summary>
        /// What the app shows for the row after metadata sources have been applied, when that differs from the
        /// platform's own grouping in <see cref="Category"/>. Null when the two are the same (or unknown).
        /// </summary>
        public string DisplayedCategory { get; set; }

        public string DisplayedCategoryKind { get; set; }

        /// <summary>Public facts about the achievement, written only to the user's own export file.</summary>
        public string Name { get; set; }

        public string Description { get; set; }

        public bool Hidden { get; set; }

        /// <summary>Readable tag names (Win Condition, Post Game ...).</summary>
        public IList<string> Tags { get; set; } = new List<string>();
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

        /// <summary>
        /// True when the list is missing values for some of the game's achievements (the platform never had them, or
        /// the saved list lacks them). Only the achievements that do have a value are in <see cref="Rows"/>, so the
        /// list's totals say nothing about a developer's budget and it never feeds the calibration statistics.
        /// </summary>
        public bool Partial { get; set; }

        /// <summary>How many achievements were left out of a partial list for having no value.</summary>
        public int OmittedRows { get; set; }

        public bool HasPlatinumRow => Rows.Any(r => IsPlatinum(r.TrophyType));

        internal static bool IsPlatinum(string type) =>
            string.Equals((type ?? string.Empty).Trim(), "platinum", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A list statistics could not use, and the plain reason, so the user can fix the cause.</summary>
    public sealed class NativeListSkip
    {
        public Guid GameId { get; set; }
        public string Title { get; set; }
        public NativePlatform Platform { get; set; }
        public string Origin { get; set; }
        public int Rows { get; set; }
        public string Reason { get; set; }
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

        public static List<NativeListRecord> Collect(IEnumerable<EstimationSourceGame> games, IEnumerable<NativeSourceList> sourceLists = null, ICollection<NativeListSkip> skipped = null, bool includePartial = false)
        {
            var result = new List<NativeListRecord>();
            var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var titles = new Dictionary<Guid, string>();
            var tagsByGameName = new Dictionary<Guid, Dictionary<string, IList<string>>>();

            // A source's whole saved list beats the game's own rows decorated from it: those rows are the other
            // platform's list, so they miss every trophy that did not match and carry that list's categories.
            var saved = (sourceLists ?? Enumerable.Empty<NativeSourceList>()).Where(l => l?.Rows != null).ToList();
            bool HasAnySavedList(Guid game, NativePlatform platform) => saved.Any(l =>
                l.GameId == game && SourcePlatform(l.SourceKey) == (NativePlatform?)platform);
            bool HasSavedList(Guid game, NativePlatform platform) => saved.Any(l =>
                l.GameId == game && SourcePlatform(l.SourceKey) == (NativePlatform?)platform &&
                (platform == NativePlatform.PlayStation ? IsCompleteTrophyList(l.Rows) : IsCompleteGamerscoreList(l.Rows)));

            foreach (var game in games ?? Enumerable.Empty<EstimationSourceGame>())
            {
                if (game?.Achievements == null) continue;
                if (game.PlayniteGameId != Guid.Empty) titles[game.PlayniteGameId] = game.Title;
                if (game.PlayniteGameId != Guid.Empty) tagsByGameName[game.PlayniteGameId] = TagsByName(game.Achievements);

                var ownPsn = !string.IsNullOrWhiteSpace(game.ProviderKey) && PsnFamilyProviders.Contains(game.ProviderKey);
                var nativeList = ownPsn || game.PointsAreGamerscore;

                // A native list is grouped by its platform's own categories (a PSN trophy group; Xbox has none), never
                // by what a metadata source set: SteamHunters, for one, files part of a base list under an "update",
                // which is not how Xbox or PlayStation group it. The shown grouping is kept for the export only.
                var rows = game.Achievements
                    .Where(a => a != null)
                    .Select(a =>
                    {
                        var ownKnown = nativeList && a.PlatformCategoryKnown;
                        var own = ownKnown ? a.PlatformCategory : a.Category;
                        var ownKind = ownKnown ? a.PlatformCategoryKind : a.CategoryKind;
                        var differs = ownKnown && (!string.Equals(a.PlatformCategory ?? string.Empty, a.Category ?? string.Empty, StringComparison.Ordinal) ||
                                                   !string.Equals(a.PlatformCategoryKind ?? string.Empty, a.CategoryKind ?? string.Empty, StringComparison.Ordinal));
                        return new NativeSourceRow
                        {
                            ApiName = a.ApiName,
                            TrophyType = a.NativeTrophyType,
                            Points = a.NativePoints,
                            Category = own,
                            CategoryKind = ownKind,
                            DisplayedCategory = differs ? a.Category : null,
                            DisplayedCategoryKind = differs ? a.CategoryKind : null,
                            Name = a.DisplayName,
                            Description = a.Description,
                            Hidden = a.IsHidden,
                            Tags = TagHints.DisplayNames(a.Tags)
                        };
                    })
                    .ToList();
                if ((ownPsn || (game.TrophiesFromPlayStationMetadata && !HasSavedList(game.PlayniteGameId, NativePlatform.PlayStation))) && IsCompleteTrophyList(rows))
                {
                    result.Add(new NativeListRecord
                    {
                        GameId = game.PlayniteGameId, Title = game.Title, Platform = NativePlatform.PlayStation,
                        Origin = ownPsn ? "Native" : "Exophase", Rows = rows
                    });
                    covered.Add(Key(game.PlayniteGameId, NativePlatform.PlayStation, null));
                }

                if (game.TrophiesFromPlayStationMetadata && !ownPsn && !HasSavedList(game.PlayniteGameId, NativePlatform.PlayStation) && !IsCompleteTrophyList(rows))
                {
                    var graded = rows.Where(r => !NativeListRecord.IsPlatinum(r.TrophyType) && EstimationPlanner.TryParseGrade(r.TrophyType, out _)).ToList();
                    if (includePartial && graded.Count > 0 && !HasAnySavedList(game.PlayniteGameId, NativePlatform.PlayStation))
                    {
                        result.Add(new NativeListRecord
                        {
                            GameId = game.PlayniteGameId, Title = game.Title, Platform = NativePlatform.PlayStation, Origin = "Exophase",
                            Rows = graded, Partial = true, OmittedRows = rows.Count(r => !NativeListRecord.IsPlatinum(r.TrophyType)) - graded.Count
                        });
                    }
                    else skipped?.Add(new NativeListSkip
                    {
                        GameId = game.PlayniteGameId, Title = game.Title, Platform = NativePlatform.PlayStation, Origin = "Exophase", Rows = rows.Count,
                        Reason = "Only some of the game's own achievements matched a PlayStation trophy, and no whole PlayStation list is saved for it yet. Refresh the game."
                    });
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
                else if (includePartial && game.PointsFromXboxMetadata && !game.PointsAreGamerscore && !HasAnySavedList(game.PlayniteGameId, NativePlatform.Xbox))
                {
                    var own = rows.Where(r => !NativeListRecord.IsPlatinum(r.TrophyType)).ToList();
                    var valued = own.Where(r => r.Points.HasValue).ToList();
                    if (valued.Count > 0)
                    {
                        result.Add(new NativeListRecord
                        {
                            GameId = game.PlayniteGameId, Title = game.Title, Platform = NativePlatform.Xbox, Origin = "Exophase",
                            Rows = valued, Partial = valued.Count < own.Count, OmittedRows = own.Count - valued.Count
                        });
                    }
                }
            }

            foreach (var list in saved)
            {
                var found = SourcePlatform(list.SourceKey);
                if (!found.HasValue) continue;
                var platform = found.Value;

                // A game's own provider list, or a complete list already taken from the game's rows, wins.
                if (covered.Contains(Key(list.GameId, platform, null))) continue;

                titles.TryGetValue(list.GameId, out var title);
                var problem = platform == NativePlatform.PlayStation ? TrophyProblem(list.Rows) : GamerscoreProblem(list.Rows);

                // For the achievements export, a list with values for only some of its achievements still has real data:
                // keep the achievements that have one and leave the others out. A list with no value at all has nothing to keep.
                if (problem != null && includePartial)
                {
                    var nonPlatinum = list.Rows.Where(r => r != null && !(platform == NativePlatform.PlayStation && NativeListRecord.IsPlatinum(r.TrophyType))).ToList();
                    var kept = platform == NativePlatform.PlayStation
                        ? nonPlatinum.Where(r => EstimationPlanner.TryParseGrade(r.TrophyType, out _)).ToList()
                        : nonPlatinum.Where(r => r.Points.HasValue).ToList();
                    if (kept.Count > 0)
                    {
                        if (tagsByGameName.TryGetValue(list.GameId, out var lentPartial)) FillTagsByName(kept, lentPartial);
                        result.Add(new NativeListRecord
                        {
                            GameId = list.GameId, Title = title, Platform = platform, Origin = "Exophase", ListName = list.ListName,
                            Rows = kept, Partial = kept.Count < nonPlatinum.Count, OmittedRows = nonPlatinum.Count - kept.Count
                        });
                        continue;
                    }
                }

                if (problem != null)
                {
                    skipped?.Add(new NativeListSkip
                    {
                        GameId = list.GameId, Title = title, Platform = platform, Origin = "Exophase",
                        Rows = list.Rows.Count, Reason = problem
                    });
                    continue;
                }

                // A saved platform list has no tags of its own; the game's own achievements (the ones PA tagged) lend them by name.
                if (tagsByGameName.TryGetValue(list.GameId, out var lent)) FillTagsByName(list.Rows, lent);

                result.Add(new NativeListRecord
                {
                    GameId = list.GameId, Title = title, Platform = platform, Origin = "Exophase",
                    ListName = list.ListName, Rows = list.Rows
                });
            }

            return result;
        }

        private static string NameKey(string name)
        {
            var chars = (name ?? string.Empty).Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray();
            return new string(chars);
        }

        /// <summary>Tags by normalised achievement name; a name two achievements share with different tags is left out (uncertain).</summary>
        internal static Dictionary<string, IList<string>> TagsByName(IEnumerable<EstimationSourceAchievement> achievements)
        {
            var map = new Dictionary<string, IList<string>>(StringComparer.Ordinal);
            var ambiguous = new HashSet<string>(StringComparer.Ordinal);
            foreach (var a in achievements ?? Enumerable.Empty<EstimationSourceAchievement>())
            {
                var key = NameKey(a?.DisplayName);
                var tags = TagHints.DisplayNames(a?.Tags);
                if (key.Length == 0 || tags.Count == 0) continue;
                if (map.TryGetValue(key, out var existing))
                {
                    if (!existing.SequenceEqual(tags)) ambiguous.Add(key);
                    continue;
                }

                map[key] = tags;
            }

            foreach (var key in ambiguous) map.Remove(key);
            return map;
        }

        internal static void FillTagsByName(IEnumerable<NativeSourceRow> rows, IDictionary<string, IList<string>> tagsByName)
        {
            foreach (var row in rows ?? Enumerable.Empty<NativeSourceRow>())
            {
                if (row == null || (row.Tags != null && row.Tags.Count > 0)) continue;
                if (tagsByName.TryGetValue(NameKey(row.Name), out var tags)) row.Tags = tags.ToList();
            }
        }

        private static NativePlatform? SourcePlatform(string sourceKey)
        {
            if (string.Equals(sourceKey, "PlayStation", StringComparison.OrdinalIgnoreCase)) return NativePlatform.PlayStation;
            if (string.Equals(sourceKey, "Xbox", StringComparison.OrdinalIgnoreCase)) return NativePlatform.Xbox;
            return null;
        }

        /// <summary>Why a saved PlayStation list cannot be used, or null when it can.</summary>
        internal static string TrophyProblem(IList<NativeSourceRow> rows)
        {
            var nonPlatinum = (rows ?? new List<NativeSourceRow>()).Where(r => r != null && !NativeListRecord.IsPlatinum(r.TrophyType)).ToList();
            var ungraded = nonPlatinum.Count(r => !EstimationPlanner.TryParseGrade(r.TrophyType, out _));
            if (nonPlatinum.Count < MinListSize) return "Fewer than " + MinListSize + " trophies in the saved list.";
            if (ungraded == nonPlatinum.Count) return "The saved list has no trophy grades yet (it was saved before grades were recorded, or the source gave none). Refresh the game.";
            if (ungraded > 0) return ungraded + " of " + nonPlatinum.Count + " trophies in the saved list have no grade.";
            return null;
        }

        /// <summary>Why a saved Xbox list cannot be used, or null when it can.</summary>
        internal static string GamerscoreProblem(IList<NativeSourceRow> rows)
        {
            var all = (rows ?? new List<NativeSourceRow>()).Where(r => r != null).ToList();
            var missing = all.Count(r => !r.Points.HasValue || r.Points.Value <= 0);
            if (all.Count < MinListSize) return "Fewer than " + MinListSize + " achievements in the saved list.";
            if (missing == all.Count) return "The saved list has no Gamerscore yet (it was saved before points were recorded, or the source gave none). Refresh the game.";
            if (missing > 0) return missing + " of " + all.Count + " achievements in the saved list have no Gamerscore.";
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
