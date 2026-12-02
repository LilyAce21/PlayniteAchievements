using System;
using System.Collections.Generic;
using System.Linq;

namespace PlayniteAchievements.Services.Estimation
{
    /// <summary>
    /// The achievement tags (Win Condition, Post Game, Collectable ...) as evidence for estimation. They are sent with
    /// each achievement as context, and they fill gaps the model left: a tag never overrides a kind the model chose
    /// with an opinion, it only decides when the model had none, or marks something the model cannot see (an ending
    /// tagged Win Condition, an achievement tagged Post Game).
    /// </summary>
    public static class TagHints
    {
        public const string WinCondition = "WinCondition";
        public const string PostGame = "PostGame";
        public const string Progression = "Progression";
        public const string SideQuest = "SideQuest";
        public const string Collectable = "Collectable";
        public const string Cumulative = "Cumulative";
        public const string Stackable = "Stackable";
        public const string Challenge = "Challenge";
        public const string Difficulty = "Difficulty";
        public const string CumulativePlus = "CumulativePlus";
        public const string CumulativeMinus = "CumulativeMinus";
        public const string Shop = "Shop";
        public const string OnlineSkill = "OnlineSkill";
        public const string TimeConsuming = "TimeConsuming";
        public const string MultiplePlaythroughsRequired = "MultiplePlaythroughsRequired";

        private static readonly Dictionary<string, string> Names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Singleplayer"] = "Singleplayer",
            ["Multiplayer"] = "Multiplayer",
            ["Progression"] = "Progression",
            ["SideQuest"] = "Side Quest",
            ["WinCondition"] = "Win Condition",
            ["PostGame"] = "Post Game",
            ["Completion"] = "Completion",
            ["Collectable"] = "Collectable",
            ["Cumulative"] = "Cumulative",
            ["Challenge"] = "Challenge",
            ["Difficulty"] = "Difficulty",
            ["Stackable"] = "Stackable",
            ["Missable"] = "Missable",
            ["Unobtainable"] = "Unobtainable",
            ["Miscellaneous"] = "Miscellaneous",

            // TrueAchievements flags the plugin keeps under their own keys (it only folds Main Storyline, Story Completed,
            // Single Player, Difficulty Specific, Collectable, Stackable, Missable and Unobtainable into the built-in tags).
            ["OfflineMode"] = "Offline Mode",
            ["OnlineMode"] = "Online Mode",
            ["OnlineOffline"] = "Online/Offline",
            ["Cooperative"] = "Cooperative",
            ["Versus"] = "Versus",
            ["HostOnly"] = "Host Only",
            ["Community"] = "Community",
            ["CumulativePlus"] = "Cumulative +",
            ["CumulativeMinus"] = "Cumulative -",
            ["Level"] = "Level",
            ["Shop"] = "Shop",
            ["Viral"] = "Viral",
            ["OnlineSkill"] = "Online Skill",
            ["PlayersRequired"] = "Players Required",
            ["TimeDate"] = "Time/Date",
            ["MultiplePlaythroughsRequired"] = "Multiple Playthroughs Required",
            ["ExternalContent"] = "External Content",
            ["TimeConsuming"] = "Time Consuming",
            ["BuggyPlus"] = "Buggy +",
            ["BuggyMinus"] = "Buggy -",
            ["PartlyDiscontinued"] = "Partly Discontinued/Unobtainable",
            ["Discontinued"] = "Discontinued"
        };

        /// <summary>Only the built-in tag keys, in a fixed order. Custom user tags and the RetroAchievements unlock-mode tags are dropped.</summary>
        public static List<string> Normalize(IEnumerable<string> keys) =>
            Names.Keys.Where(k => (keys ?? Enumerable.Empty<string>()).Any(x => string.Equals(x?.Trim(), k, StringComparison.OrdinalIgnoreCase))).ToList();

        /// <summary>The readable names sent to the model and written to the export.</summary>
        public static List<string> DisplayNames(IEnumerable<string> keys) =>
            Normalize(keys).Select(k => Names[k]).ToList();

        // What a tag is worth, measured on the user's native library (about 10,900 Xbox values in lists of exactly 1,000 G,
        // 14,100 PlayStation trophies). Against all achievements, whose median is 0.8 of their list's average value and
        // whose gold share is 11%: Time Consuming 1.65 and 44% gold, Difficulty 1.25 and 29%, Multiple Playthroughs
        // Required 1.12 and 30%, Stackable 1.5 and 27%, Time/Date 1.0 and 23%. Applied at about half strength because
        // difficulty and kind already carry part of it; the strongest matching tag counts, they do not add up.
        private static readonly (string Tag, double Bonus, double Weight)[] Rewarded =
        {
            (TimeConsuming, 0.10, 1.5),
            (Difficulty, 0.07, 1.25),
            (MultiplePlaythroughsRequired, 0.05, 1.2),
            ("Stackable", 0.04, 1.2),
            ("TimeDate", 0.03, 1.1)
        };

        private static bool Has(ICollection<string> tags, string key) =>
            tags != null && tags.Any(t => string.Equals(t, key, StringComparison.OrdinalIgnoreCase));

        /// <summary>Fills gaps in the model's scores from the tags. Returns how many scores changed.</summary>
        public static int Apply(IList<AchievementScore> scores, IDictionary<string, IList<string>> tagsByApiName)
        {
            if (scores == null || tagsByApiName == null) return 0;
            var changed = 0;

            foreach (var s in scores)
            {
                if (s == null || !tagsByApiName.TryGetValue(s.ApiName ?? string.Empty, out var tags) || tags == null || tags.Count == 0) continue;
                var before = (s.Kind, s.Phase, s.Difficulty, s.EndingRole);

                // Beating the game: an ending the model did not flag is at least an ordinary ending.
                if (Has(tags, WinCondition) && s.EndingRole == EndingRole.None)
                {
                    s.EndingRole = EndingRole.Standard;
                    if (s.Kind == AchievementKind.Unknown) s.Kind = AchievementKind.StoryMilestone;
                }

                // Content after the credits sits late in the game whatever the model guessed.
                // Needing a second playthrough (or New Game+) puts it after the story too.
                if (Has(tags, PostGame) || Has(tags, MultiplePlaythroughsRequired)) s.Phase = GamePhase.Late;

                // The kind: the tag decides only when the model had no real opinion (unknown, or a catch-all optional).
                var noOpinion = s.Kind == AchievementKind.Unknown || s.Kind == AchievementKind.Optional;
                if (noOpinion)
                {
                    if (Has(tags, Collectable)) s.Kind = AchievementKind.Collectible;
                    else if (Has(tags, Cumulative) || Has(tags, CumulativePlus) || Has(tags, CumulativeMinus) || Has(tags, TimeConsuming) || Has(tags, Stackable)) s.Kind = AchievementKind.Grind;
                    else if (Has(tags, Shop)) s.Kind = AchievementKind.Collectible;
                    else if (Has(tags, Challenge)) s.Kind = AchievementKind.Challenge;
                    else if (Has(tags, Progression)) s.Kind = AchievementKind.StoryMilestone;
                    else if (Has(tags, SideQuest)) s.Kind = AchievementKind.Optional;
                }

                // Challenge, Difficulty, Online Skill and Time Consuming say it asks real skill or time: never trivial.
                if ((Has(tags, Challenge) || Has(tags, Difficulty) || Has(tags, OnlineSkill) || Has(tags, TimeConsuming) || Has(tags, MultiplePlaythroughsRequired)) && s.Difficulty < 3) s.Difficulty = 3;

                var strongest = Rewarded.Where(r => Has(tags, r.Tag)).OrderByDescending(r => r.Bonus).Cast<(string Tag, double Bonus, double Weight)?>().FirstOrDefault();
                s.TagValueBonus = strongest?.Bonus ?? 0.0;
                s.TagWeightFactor = strongest?.Weight ?? 1.0;

                if (!Equals(before, (s.Kind, s.Phase, s.Difficulty, s.EndingRole))) changed++;
            }

            return changed;
        }
    }
}
