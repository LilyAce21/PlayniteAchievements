using System;
using System.Collections.Generic;

namespace PlayniteAchievements.Services.Estimation
{
    /// <summary>PSN trophy grade. Platinum is deliberately absent: the plugin already creates one per game.</summary>
    public enum TrophyGrade
    {
        Bronze = 0,
        Silver = 1,
        Gold = 2
    }

    public enum AchievementKind
    {
        Unknown = 0,
        Tutorial,
        StoryMilestone,
        Boss,
        Collectible,
        TrueEnding,
        Grind,
        Optional,
        Challenge
    }

    public enum GamePhase
    {
        Unknown = 0,
        Early,
        Mid,
        Late
    }

    public enum GameProfile
    {
        Unknown = 0,
        ShortEasy,
        LongHard,
        CompletionistHeavy
    }

    /// <summary>
    /// What an ending achievement is next to the game's other endings. Only meaningful in a game with more than one.
    /// </summary>
    public enum EndingRole
    {
        /// <summary>Not an ending achievement.</summary>
        None = 0,

        /// <summary>One of several endings the game treats as equals (or its only ending).</summary>
        Standard,

        /// <summary>A notable extra route (an evil, secret or very demanding ending) that is not the true one.</summary>
        Alternate,

        /// <summary>The ending the game or its community regards as the true, canonical or best one.</summary>
        True
    }

    /// <summary>Why a developer might give an achievement an unusual Gamerscore: a joke or theme, or a failure moment.</summary>
    public enum SpecialValueKind
    {
        None = 0,
        Joke,
        Failure
    }

    public enum CategoryKind
    {
        Base = 0,
        Dlc,
        Update,
        Mixed
    }

    /// <summary>How strictly the PSN point budget shapes the grades, at every list size.</summary>
    public enum BudgetPreset
    {
        /// <summary>Strict: follows the native budget (about 1,000 non-platinum points, rising with the list) closely.</summary>
        Native = 0,

        /// <summary>
        /// The budget is a strong guide, not a rule. Achievements that clearly deserve a grade by value keep it even
        /// when the budget would change it, within limits; the rest are moved toward the budget.
        /// </summary>
        ValueBased
    }

    /// <summary>
    /// The model's judgement of one achievement. This is the only per-achievement data the
    /// estimators consume, and it carries no player state of any kind.
    /// </summary>
    public sealed class AchievementScore
    {
        public string ApiName { get; set; }

        /// <summary>1 (trivial) to 5 (extreme).</summary>
        public int Difficulty { get; set; } = 3;

        /// <summary>Added to the value score by TagHints for tags real lists reward (Time Consuming, Difficulty ...). Zero when none.</summary>
        public double TagValueBonus { get; set; }

        /// <summary>Multiplies the Gamerscore weight, set by TagHints from the same tags. 1 when none.</summary>
        public double TagWeightFactor { get; set; } = 1.0;

        public AchievementKind Kind { get; set; }

        public GamePhase Phase { get; set; }

        public bool IsCapstone { get; set; }

        /// <summary>For an ending achievement, how it ranks among the game's endings. None for everything else.</summary>
        public EndingRole EndingRole { get; set; }

        /// <summary>Groups kill counts, win counts, level completions and similar ladders. Null for none.</summary>
        public string SeriesId { get; set; }

        /// <summary>Position inside the series (1 = first). Zero when unknown.</summary>
        public int SeriesPosition { get; set; }

        /// <summary>1 to 10, only asked for in blind tests; zero when not asked. No estimate uses it.</summary>
        public int Effort { get; set; }

        /// <summary>The model's confidence in this one score, 0 to 1.</summary>
        public double Confidence { get; set; } = 1.0;

        /// <summary>Category the achievement belongs to (for example a DLC pack name), when known.</summary>
        public string Category { get; set; }

        /// <summary>True when web research about this achievement was available when it was scored.</summary>
        public bool Researched { get; set; }

        /// <summary>
        /// Set only when the achievement itself clearly sets up an unusual value: a joke or a themed number, or a
        /// failure moment (losing, dying, doing something badly on purpose). Code decides whether it is used.
        /// </summary>
        public SpecialValueKind SpecialKind { get; set; }

        /// <summary>The Gamerscore the developer would plausibly have chosen for the special case (0 allowed for failure).</summary>
        public int? SpecialValue { get; set; }

        /// <summary>How sure the model is that this special value is right in this exact context (0 to 1). Only near-certainty is used.</summary>
        public double SpecialConfidence { get; set; }
    }

    /// <summary>Game-level judgement that accompanies the per-achievement scores.</summary>
    public sealed class GameScoring
    {
        public GameProfile Profile { get; set; }

        /// <summary>Overall confidence, 0 to 1. Low values make the estimator lean on structure and budget.</summary>
        public double OverallConfidence { get; set; } = 1.0;

        /// <summary>True when the achievements are essentially identical (hidden-object style sets).</summary>
        public bool IsUniformSet { get; set; }

        public Dictionary<string, CategoryKind> CategoryKinds { get; set; } = new Dictionary<string, CategoryKind>(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class EstimationSettings
    {
        public BudgetPreset Preset { get; set; } = BudgetPreset.Native;

        /// <summary>
        /// The top of the non-platinum trophy point band: the most a list's trophies add up to without the
        /// platinum. 1,050 in the user's native library (22 of 45 platinum lists sit exactly there); fitted
        /// from the user's own lists by the "Fit from my library" action.
        /// </summary>
        public int TrophyBudget { get; set; } = 1050;

        /// <summary>
        /// How far below <see cref="TrophyBudget"/> the band reaches. In the user's native library every
        /// platinum list lands between 960 and 1,050, so the band is 90 wide.
        /// </summary>
        public int TrophyBudgetBandWidth { get; set; } = 90;

        /// <summary>
        /// Where a small list's target sits below the top of the band. In the user's library (334 platinum lists) lists of
        /// up to about 25 trophies have a median total of about 990, 26 to 35 about 1,005, 36 to 49 about 1,035 and 50 to 65
        /// 1,050, so the target starts 60 under the top and climbs. The band's hard bottom stays 90 under the top (960).
        /// </summary>
        public int TrophySmallListOffset { get; set; } = 60;

        /// <summary>List size where the target starts to climb from the small-list target to the top of the band.</summary>
        public int TrophyBandRampStart { get; set; } = 22;

        /// <summary>List size where the target reaches the top of the band (lists of about 50 trophies and up mostly sit at it).</summary>
        public int TrophyBandRampEnd { get; set; } = 52;

        /// <summary>Per-trophy floor (all bronze). Past about 70 trophies the floor exceeds the band.</summary>
        public int TrophyFloorPerTrophy { get; set; } = 15;

        /// <summary>How many trophies past the point where the floor meets the band it takes the headroom above the floor to peak.</summary>
        public int TrophyHeadroomRise { get; set; } = 60;

        /// <summary>
        /// How far above the all-bronze floor a long base list's target sits (0.30 = 30% above). None by default: the one
        /// native base list past 70 trophies in the user's library (96 trophies, 1,440 points) is exactly the floor, and
        /// every list of 61 to 65 sits at 1,050. A long list goes over its budget only through clearly earned grades,
        /// within the native exception limit. Kept as a setting for libraries that show otherwise.
        /// </summary>
        public double TrophyHeadroomAtPeak { get; set; } = 0.0;

        /// <summary>The most a DLC or update pack's trophies add up to (the long-standing 200 limit, 195 in practice).</summary>
        public int TrophyPackBudget { get; set; } = 195;

        /// <summary>
        /// A base list with fewer trophies than this is graded on its milestones, story beats and difficulty alone:
        /// it can never come near the band, so the budget is only a light reference there. Twelve, because even
        /// ten gold trophies add up to 900, short of the 960 that the bottom of the band needs, so a platinum
        /// list this small cannot exist natively and the budget has nothing to say about it.
        /// </summary>
        public int TrophySmallListLogicBelow { get; set; } = 12;

        /// <summary>Gamerscore of one block (1,000 on Xbox).</summary>
        public int GamerscoreBlockTotal { get; set; } = 1000;

        /// <summary>Most achievements in one Gamerscore block (100 on Xbox).</summary>
        public int GamerscoreBlockSize { get; set; } = 100;

        /// <summary>
        /// Xbox requires at least this many achievements in a title, so a list smaller than this can never
        /// carry (or be given) Gamerscore. Also means a full 1,000 G block could not be reached.
        /// </summary>
        public int GamerscoreMinAchievements { get; set; } = 10;

        public int GamerscoreMinValue { get; set; } = 5;

        public int GamerscoreMaxValue { get; set; } = 200;

        public int GamerscoreStep { get; set; } = 5;

        /// <summary>
        /// When true (the default), generated Gamerscore prefers the values developers use most often (5, 10, 15, 20,
        /// 25, 30, 40, 50, 75, 100, 150, 200) and only uses another multiple of the step where no mix of those values
        /// can make the block total exact.
        /// </summary>
        public bool GamerscorePreferCommonValues { get; set; } = true;

        /// <summary>
        /// Allows a rare joke, themed or failure-moment value (for example 1 G or a themed number, or 0 G for a failure in
        /// a DLC or update) where the achievement clearly sets it up. Several may share a block when each is near-certain; never more than a tenth of it.
        /// </summary>
        public bool GamerscoreAllowSpecialValues { get; set; } = true;

        /// <summary>The common values, in Gamerscore. Values outside the min/max or off the step are ignored.</summary>
        public int[] GamerscoreCommonValues { get; set; } = { 5, 10, 15, 20, 25, 30, 40, 50, 75, 100, 150, 200 };
    }

    public sealed class TrophyEstimate
    {
        public string ApiName { get; set; }

        public TrophyGrade Grade { get; set; }

        /// <summary>Short explanation: the gold reason, "uniform set", "budget", "fill-in" and so on.</summary>
        public string Reason { get; set; }

        /// <summary>The trophy type string PA stores (lowercase "bronze", "silver", "gold").</summary>
        public string TrophyType
        {
            get
            {
                switch (Grade)
                {
                    case TrophyGrade.Gold: return "gold";
                    case TrophyGrade.Silver: return "silver";
                    default: return "bronze";
                }
            }
        }
    }

    public sealed class GamerscoreEstimate
    {
        public string ApiName { get; set; }

        public int Value { get; set; }

        /// <summary>Zero-based block the value belongs to.</summary>
        public int Block { get; set; }
    }
}
