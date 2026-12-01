using System;
using System.Collections.Generic;
using System.Linq;

namespace PlayniteAchievements.Services.Estimation
{
    public sealed class TrophyEstimationInput
    {
        /// <summary>The model's scores for every achievement in the list, native or not.</summary>
        public IList<AchievementScore> Scores { get; set; } = new List<AchievementScore>();

        /// <summary>
        /// The achievements to generate for. Null means every achievement without a native grade.
        /// Anything with a native grade is never generated, whatever this contains.
        /// </summary>
        public ISet<string> Targets { get; set; }

        /// <summary>Native PSN grades already in this list, by api name.</summary>
        public IDictionary<string, TrophyGrade> NativeGrades { get; set; } =
            new Dictionary<string, TrophyGrade>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Native Xbox Gamerscore values for the same game, by api name. Compared by rank within
        /// the list, never by raw number.
        /// </summary>
        public IDictionary<string, int> OtherPlatformValues { get; set; } =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        public GameScoring Game { get; set; } = new GameScoring();

        public EstimationSettings Settings { get; set; } = new EstimationSettings();
    }

    /// <summary>
    /// Estimates the PSN trophy grade (bronze, silver or gold) a developer would most likely have
    /// chosen. Platinum is never generated or budgeted. Trophy points exist only inside this class,
    /// as the unit the budget is measured in; they are never returned.
    /// </summary>
    public static class TrophyGradeEstimator
    {
        internal const int BronzePoints = 15;
        internal const int SilverPoints = 30;
        internal const int GoldPoints = 90;

        internal const double DefaultSilverCut = 0.45;
        internal const double DefaultGoldCut = 0.75;

        /// <summary>List size where a 15-point floor times the count reaches the default budget.</summary>
        private const int TighteningStart = 65;
        private const int TighteningSpan = 135;

        private const int MinNativesForFit = 4;

        /// <summary>
        /// From this many trophies on, gold is reserved for true capstones: the capstone itself (end
        /// of the story and similar beats), a true ending, or the last step of a real ladder. A hard
        /// challenge only counts at the extreme end of difficulty (5), because in huge
        /// undifferentiated lists (Geometry Dash, Cookie Clicker) the model rates far too many
        /// items as hard.
        /// </summary>
        internal const int LargeListThreshold = 100;

        public static List<TrophyEstimate> Estimate(TrophyEstimationInput input)
        {
            var result = new List<TrophyEstimate>();
            if (input?.Scores == null || input.Scores.Count == 0) return result;

            var settings = input.Settings ?? new EstimationSettings();
            var game = input.Game ?? new GameScoring();
            var natives = input.NativeGrades ?? new Dictionary<string, TrophyGrade>(StringComparer.OrdinalIgnoreCase);

            var scores = input.Scores
                .Where(s => s != null && !string.IsNullOrWhiteSpace(s.ApiName))
                .GroupBy(s => s.ApiName, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();

            // Hard rules 1 and 3: native data is never a target.
            var targets = scores
                .Where(s => !natives.ContainsKey(s.ApiName))
                .Where(s => input.Targets == null || input.Targets.Contains(s.ApiName))
                .ToList();
            if (targets.Count == 0) return result;

            if (game.IsUniformSet)
            {
                return targets
                    .Select(s => new TrophyEstimate { ApiName = s.ApiName, Grade = TrophyGrade.Bronze, Reason = "uniform set" })
                    .ToList();
            }

            var effective = scores.ToDictionary(s => s.ApiName, s => ValueScoring.Effective(s, game), StringComparer.OrdinalIgnoreCase);
            var goldReasons = GoldReasons(scores, scores.Count >= LargeListThreshold);

            var otherPercentiles = ValueScoring.Percentiles(input.OtherPlatformValues);
            var hasNativeGrades = natives.Count > 0;

            return hasNativeGrades
                ? EstimateFillIns(targets, scores, natives, effective, goldReasons, otherPercentiles, game)
                : EstimateFullList(targets, effective, goldReasons, otherPercentiles, settings, game);
        }

        // ---------------------------------------------------------------------------------
        // Case A / C: no native grades on this platform. Thresholds first, budget second.
        // ---------------------------------------------------------------------------------
        private static List<TrophyEstimate> EstimateFullList(
            List<AchievementScore> targets,
            Dictionary<string, double> effective,
            Dictionary<string, string> goldReasons,
            Dictionary<string, double> otherPercentiles,
            EstimationSettings settings,
            GameScoring game)
        {
            var n = targets.Count;

            // The other platform's value rank is a prior when no overlap exists to learn from.
            double ScoreOf(AchievementScore s)
            {
                var value = effective[s.ApiName];
                return otherPercentiles.TryGetValue(s.ApiName, out var percentile)
                    ? 0.5 * value + 0.5 * percentile
                    : value;
            }

            var scoreByName = targets.ToDictionary(s => s.ApiName, ScoreOf, StringComparer.OrdinalIgnoreCase);

            var grades = new Dictionary<string, TrophyGrade>(StringComparer.OrdinalIgnoreCase);
            var reasons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // The base game and each DLC pack are budgeted on their own, the way developers hand out
            // trophy points (a base list near 1,050 and each pack near 195), not as one long list.
            var groups = SplitIntoBudgetGroups(targets, game);
            foreach (var group in groups)
            {
                var members = group.Members;
                var silverCut = DefaultSilverCut;
                var goldCut = DefaultGoldCut;
                Tighten(members.Count, ref silverCut, ref goldCut);

                var goldReasonsForGroup = GoldReasons(members, members.Count >= LargeListThreshold);
                foreach (var s in members)
                {
                    var score = scoreByName[s.ApiName];
                    var grade = GradeFor(score, silverCut, goldCut, goldReasonsForGroup.TryGetValue(s.ApiName, out var reason) ? reason : null, out var why);
                    grades[s.ApiName] = grade;
                    reasons[s.ApiName] = why;
                }

                if (!group.IsPack && members.Count < settings.TrophySmallListLogicBelow)
                {
                    // Too small to ever come near the band: milestones, story beats and difficulty decide, and the
                    // budget is only a reference (a list should not collapse into a single grade without cause).
                    AvoidCollapse(members, scoreByName, goldReasonsForGroup, grades, reasons);
                    continue;
                }

                // How deserving the list is: its value-based total against the typical total for its size. This moves the
                // target within the range real lists of this size reach; it does not replace the budget.
                var initialTotal = members.Sum(m => PointsOf(grades[m.ApiName]));
                var floorTotal = settings.TrophyFloorPerTrophy * members.Count;
                double LeanAgainst(int typical) => Math.Max(-1.0, Math.Min(1.0, (initialTotal - typical) / (double)Math.Max(1, typical - floorTotal)));

                if (group.IsPack)
                {
                    var typical = PackBudgetTarget(members.Count, settings);
                    ApplyBudget(members, scoreByName, grades, reasons, settings, silverCut, goldCut,
                        PackBudgetTarget(members.Count, settings, LeanAgainst(typical)), isPack: true);
                }
                else
                {
                    var top = Math.Max(settings.TrophyFloorPerTrophy, settings.TrophyBudget);
                    var typical = BudgetTarget(members.Count, settings);
                    ApplyBudget(members, scoreByName, grades, reasons, settings, silverCut, goldCut,
                        BudgetTarget(members.Count, settings, LeanAgainst(typical)),
                        Math.Max(settings.TrophyFloorPerTrophy, top - Math.Max(0, settings.TrophyBudgetBandWidth)), top);
                }
            }

            return targets
                .Select(s => new TrophyEstimate { ApiName = s.ApiName, Grade = grades[s.ApiName], Reason = reasons[s.ApiName] })
                .ToList();
        }

        internal sealed class BudgetGroup
        {
            public List<AchievementScore> Members { get; } = new List<AchievementScore>();
            public bool IsPack { get; set; }
        }

        /// <summary>
        /// The base game's achievements first, then one group per DLC category. Achievements with no category, or in a
        /// base, mixed or update one, belong to the base game: on PlayStation and Xbox a free update has no points budget
        /// of its own (no update pack in the user's native library, 840 DLC packs; a "Boating Update" that SteamHunters
        /// files separately is part of the base list there). Order follows first appearance.
        /// </summary>
        internal static List<BudgetGroup> SplitIntoBudgetGroups(List<AchievementScore> targets, GameScoring game)
        {
            var baseGroup = new BudgetGroup();
            var packs = new Dictionary<string, BudgetGroup>(StringComparer.OrdinalIgnoreCase);
            var order = new List<BudgetGroup>();

            foreach (var s in targets)
            {
                var isPack = !string.IsNullOrWhiteSpace(s.Category) &&
                             game?.CategoryKinds != null &&
                             game.CategoryKinds.TryGetValue(s.Category, out var kind) &&
                             kind == CategoryKind.Dlc;
                if (!isPack)
                {
                    baseGroup.Members.Add(s);
                    continue;
                }

                if (!packs.TryGetValue(s.Category, out var pack))
                {
                    pack = new BudgetGroup { IsPack = true };
                    packs[s.Category] = pack;
                    order.Add(pack);
                }

                pack.Members.Add(s);
            }

            var result = new List<BudgetGroup>();
            if (baseGroup.Members.Count > 0) result.Add(baseGroup);
            result.AddRange(order);
            return result;
        }

        /// <summary>
        /// For a list too small to follow the budget: if value alone left every trophy on one grade, lift the
        /// best-justified trophy so the list reads like a real one (a capstone or ending to gold, else the
        /// strongest to silver). A list that already has variety is left exactly as the value logic made it.
        /// </summary>
        private static void AvoidCollapse(
            List<AchievementScore> members,
            Dictionary<string, double> scoreByName,
            Dictionary<string, string> goldReasons,
            Dictionary<string, TrophyGrade> grades,
            Dictionary<string, string> reasons)
        {
            if (members.Count < 3) return;
            if (members.Select(m => grades[m.ApiName]).Distinct().Count() > 1) return;
            if (grades[members[0].ApiName] != TrophyGrade.Bronze) return;

            var best = members
                .OrderByDescending(m => (goldReasons.ContainsKey(m.ApiName) ? 10.0 : 0.0) + scoreByName[m.ApiName])
                .ThenBy(m => m.ApiName, StringComparer.OrdinalIgnoreCase)
                .First();
            var hasReason = goldReasons.TryGetValue(best.ApiName, out var why);
            grades[best.ApiName] = hasReason ? TrophyGrade.Gold : TrophyGrade.Silver;
            reasons[best.ApiName] = hasReason ? "small list: " + why : "small list: best justified";
        }

        /// <summary>
        /// Raises the silver and gold cuts for long lists, so the share of silver and gold
        /// tightens smoothly toward a bronze-dominant mix. Whole-list effect, no cliff.
        /// </summary>
        internal static void Tighten(int count, ref double silverCut, ref double goldCut)
        {
            if (count <= TighteningStart) return;
            var t = Math.Min(1.0, (count - TighteningStart) / (double)TighteningSpan);
            silverCut += 0.20 * t;
            goldCut += 0.15 * t;
        }

        private static TrophyGrade GradeFor(double score, double silverCut, double goldCut, string goldReason, out string reason)
        {
            if (score >= goldCut)
            {
                if (!string.IsNullOrEmpty(goldReason))
                {
                    reason = goldReason;
                    return TrophyGrade.Gold;
                }

                // Gold requires a stated reason; without one it drops to silver.
                reason = "no gold reason";
                return TrophyGrade.Silver;
            }

            if (score >= silverCut)
            {
                reason = "value";
                return TrophyGrade.Silver;
            }

            reason = "value";
            return TrophyGrade.Bronze;
        }

        /// <summary>
        /// Gold reasons the model's data can justify: a capstone, a true ending, a hard challenge,
        /// or a major completion (the last step of a real ladder).
        /// </summary>
        internal static Dictionary<string, string> GoldReasons(IList<AchievementScore> scores, bool largeList = false)
        {
            var reasons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            var seriesLast = scores
                .Where(s => !string.IsNullOrWhiteSpace(s.SeriesId))
                .GroupBy(s => s.SeriesId, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() >= 3)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(s => s.SeriesPosition).First().ApiName, StringComparer.OrdinalIgnoreCase);

            foreach (var s in scores)
            {
                string reason = null;
                if (s.IsCapstone) reason = "capstone";
                else if (s.Kind == AchievementKind.TrueEnding) reason = "true ending";
                // Real lists with several endings grade them alike far more often than not (23 of 28 Win Condition sets in
                // one library are all the same grade, mostly gold), so any ending is a reason; the Gamerscore side is
                // where a true or a demanding ending is told apart.
                else if (s.EndingRole != EndingRole.None) reason = "ending";
                else if (s.Difficulty >= 5 || (!largeList && s.Kind == AchievementKind.Challenge && s.Difficulty >= 4)) reason = "hard challenge";
                else if (!string.IsNullOrWhiteSpace(s.SeriesId) &&
                         seriesLast.TryGetValue(s.SeriesId, out var last) &&
                         string.Equals(last, s.ApiName, StringComparison.OrdinalIgnoreCase) &&
                         s.Difficulty >= 3) reason = "major completion";

                if (reason != null) reasons[s.ApiName] = reason;
            }

            return reasons;
        }

        // ---------------------------------------------------------------------------------
        // Budget nudging
        // ---------------------------------------------------------------------------------
        private static int PointsOf(TrophyGrade grade)
        {
            switch (grade)
            {
                case TrophyGrade.Gold: return GoldPoints;
                case TrophyGrade.Silver: return SilverPoints;
                default: return BronzePoints;
            }
        }

        /// <summary>
        /// The budget target for a base list of this size, one continuous curve. Inside the band (960 to 1,050 in
        /// the user's native library) small lists sit low and lists of about 50 trophies and up sit at the top.
        /// Where the all-bronze floor meets the top of the band (about 70 trophies) the target follows the floor,
        /// with a headroom above it that rises and then fades to nothing, so a long list is bronze-dominant. The
        /// target never falls as the list grows, never jumps, and is never more than an all-gold list.
        /// </summary>
        internal static int BudgetTarget(int count, EstimationSettings settings, double lean = 0)
        {
            if (count <= 0) return 0;

            var high = Math.Max(settings.TrophyFloorPerTrophy, settings.TrophyBudget);
            var low = Math.Max(settings.TrophyFloorPerTrophy, high - Math.Max(0, settings.TrophyBudgetBandWidth));

            // Small lists sit below the top of the band and climb to it (the offset is fitted from the user's library),
            // never below the band's own bottom.
            var small = Math.Max(low, high - Math.Max(0, settings.TrophySmallListOffset));
            var rampStart = settings.TrophyBandRampStart;
            var rampEnd = Math.Max(rampStart + 1, settings.TrophyBandRampEnd);
            var band = small + (high - small) * Smooth((count - rampStart) / (double)(rampEnd - rampStart));

            var floorTotal = settings.TrophyFloorPerTrophy * (double)count;
            var crossover = high / (double)settings.TrophyFloorPerTrophy;
            var peakAt = crossover + Math.Max(1, settings.TrophyHeadroomRise);
            // The headroom rises to its peak and then stays: a long list is a base game plus further packs, and in
            // real libraries those keep their share of silver and gold (Dead by Daylight, 296 trophies, sits about
            // a third above the all-bronze floor), so the target keeps growing with the list instead of fading to
            // the floor.
            var headroom = settings.TrophyHeadroomAtPeak * Smooth((count - crossover) / (peakAt - crossover));

            var typical = Math.Max(band, floorTotal * (1 + headroom));

            // Where inside the range real lists of this size fall depends on the list itself: one full of deserved
            // grades sits toward the top of the band, one of easy collectibles toward the bottom of what real lists
            // of this size reach. Only inside the band; a list the floor has pushed past it has no room to move.
            if (lean != 0 && typical <= high)
            {
                var envelopeLow = EnvelopeLow(count, low, high, settings);
                lean = Math.Max(-1.0, Math.Min(1.0, lean));
                typical = lean >= 0 ? typical + lean * (high - typical) : typical + lean * (typical - envelopeLow);
            }

            var target = (int)Math.Round(typical);
            return Math.Min(target, GoldPoints * count);
        }

        /// <summary>
        /// The lowest total real platinum lists of this size reach (10th percentile in the user's library): the bottom of the
        /// band up to about 35 trophies, then climbing to 1,005 (15 under the top) by 52, as bigger lists sit closer to it.
        /// </summary>
        internal static double EnvelopeLow(int count, double bandLow, double bandHigh, EstimationSettings settings)
        {
            var t = Smooth((count - 35.0) / (settings.TrophyBandRampEnd - 35.0));
            return bandLow + (Math.Max(bandLow, bandHigh - 45) - bandLow) * t;
        }

        /// <summary>
        /// Median points of a DLC pack by its trophy count, from the 607 packs in the user's native library:
        /// one trophy is a silver, two or three come to 45, four are about 150, five or six about 170, and from seven up a
        /// pack adds up to 195. (Index = trophy count.)
        /// </summary>
        private static readonly int[] PackBudgetBySize = { 0, 30, 45, 45, 150, 170, 170 };

        /// <summary>
        /// The budget target for a DLC pack: the median real pack of that size, then the pack limit (195) from
        /// seven trophies up, and never below the all-bronze floor (a 27-trophy pack simply has 405).
        /// </summary>
        internal static int PackBudgetTarget(int count, EstimationSettings settings, double lean = 0)
        {
            if (count <= 0) return 0;

            var floorTotal = settings.TrophyFloorPerTrophy * count;
            var typical = Math.Max(count < PackBudgetBySize.Length ? PackBudgetBySize[count] : settings.TrophyPackBudget, floorTotal);

            // A pack of a given size varies too (a ten-trophy pack is 195 as three silvers, or 165 as one): a pack full
            // of deserved grades sits at the top of its range, a thin one toward the bottom.
            lean = Math.Max(-1.0, Math.Min(1.0, lean));
            var cap = Math.Max(typical, settings.TrophyPackBudget);
            var packLow = floorTotal + 0.35 * (typical - floorTotal);
            var leaned = lean >= 0 ? typical + lean * (cap - typical) : typical + lean * (typical - packLow);
            return Math.Min((int)Math.Round(Math.Max(leaned, floorTotal)), GoldPoints * count);
        }

        /// <summary>
        /// The share of the points above the all-bronze floor that real lists spend on golds rather than silvers, by list
        /// size, measured on the user's native library: a small list is almost all gold (92% at 12 to 16 trophies), and
        /// the share falls steadily as the list grows (79% at 21 to 25, 61% at 36 to 42, 53% at 43 to 49), rising again
        /// only where very little is left above the floor. Packs of seven or fewer take about half in gold; larger packs
        /// are silvers only.
        /// </summary>
        internal static double GoldExtraShare(int count, bool isPack, double initialShare = double.NaN)
        {
            var prior = GoldExtraSharePrior(count, isPack);
            if (double.IsNaN(initialShare) || prior <= 0) return prior;

            // Real lists of one size differ a lot (at 36 to 42 trophies the gold share runs from about a third to
            // over four fifths), so the list's own value-based mix moves the share within that real spread.
            var spread = 1.25 * GoldShareSpread(count, isPack);
            var z = Math.Max(-1.0, Math.Min(1.0, (initialShare - prior) / 0.25));
            return Math.Max(0.0, Math.Min(1.0, prior + z * spread));
        }

        /// <summary>The standard deviation of the gold share across real lists of this size (the user's library).</summary>
        private static double GoldShareSpread(int count, bool isPack)
        {
            if (isPack) return 0.25;
            var sizes = new[] { 12.0, 20, 25, 30, 35, 42, 49, 55, 65 };
            var sds = new[] { 0.05, 0.05, 0.06, 0.10, 0.13, 0.16, 0.17, 0.20, 0.18 };
            if (count <= sizes[0]) return sds[0];
            for (var i = 1; i < sizes.Length; i++)
            {
                if (count > sizes[i]) continue;
                return sds[i - 1] + (sds[i] - sds[i - 1]) * (count - sizes[i - 1]) / (sizes[i] - sizes[i - 1]);
            }

            return sds[sds.Length - 1];
        }

        private static double GoldExtraSharePrior(int count, bool isPack)
        {
            if (isPack)
            {
                return count >= 8 ? 0.0 : count == 7 ? 0.6 : 0.45;
            }

            var sizes = new[] { 12.0, 16, 18.5, 23, 28, 33, 39, 46, 53, 60 };
            var shares = new[] { 0.93, 0.92, 0.88, 0.79, 0.72, 0.67, 0.61, 0.53, 0.56, 0.70 };
            if (count <= sizes[0]) return shares[0];
            for (var i = 1; i < sizes.Length; i++)
            {
                if (count > sizes[i]) continue;
                var t = (count - sizes[i - 1]) / (sizes[i] - sizes[i - 1]);
                return shares[i - 1] + (shares[i] - shares[i - 1]) * t;
            }

            return shares[shares.Length - 1];
        }

        private static double Smooth(double x)
        {
            var t = ValueScoring.Clamp01(x);
            return t * t * (3 - 2 * t); // smoothstep: flat at both ends
        }

        /// <summary>How close to the budget the grades are brought: tight for Native, still aiming at it for Value-based.</summary>
        private static double Tolerance(BudgetPreset preset) => preset == BudgetPreset.Native ? 0.03 : 0.08;

        /// <summary>
        /// Value-based preset: the most the exceptions may pull the total away from the budget (25%).
        /// Beyond that, the least clear exceptions are given back to the budget.
        /// </summary>
        private const double ExceptionLimit = 0.25;

        /// <summary>
        /// Native preset, large lists: the most that clearly deserved grades may carry the total past the budget (15%).
        /// A long list cannot hold every deserved silver inside its budget, so it goes over in increments, but only
        /// for grades that are clearly earned and only up to this limit.
        /// </summary>
        private const double NativeLargeListExceptionLimit = 0.15;

        /// <summary>
        /// Value-based preset: how far past a grade's cut a score must be for the grade to count as clearly
        /// deserved (and so to be kept even when the budget would change it).
        /// </summary>
        private const double ClearMargin = 0.08;

        /// <summary>
        /// Brings the list's total toward the budget.
        /// <para>
        /// Native preset: strict. The budget only nudges: when the value-based grades already sit inside a tight
        /// band nothing changes; outside it, the mix the scores suggested is scaled to the band (a list keeps its
        /// shape, with a real middle of silvers) and grades are handed out in merit order.
        /// </para>
        /// <para>
        /// Value-based preset: the budget is a strong guide, not a rule, at every list size. Achievements that
        /// clearly deserve their grade by value (a clear gold with a stated reason, a clear silver, a clearly
        /// trivial bronze) keep it even when a strict budget would have changed it, and only the borderline ones
        /// are moved toward the budget. The exceptions are limited: if they would pull the total more than a
        /// quarter away from the budget, the least clear ones are given back to it.
        /// </para>
        /// </summary>
        private static void ApplyBudget(
            List<AchievementScore> targets,
            Dictionary<string, double> scoreByName,
            Dictionary<string, TrophyGrade> grades,
            Dictionary<string, string> reasons,
            EstimationSettings settings,
            double silverCut,
            double goldCut,
            int target,
            int? bandLow = null,
            int? bandHigh = null,
            bool isPack = false)
        {
            var n = targets.Count;
            var largeList = n >= LargeListThreshold;
            var valueBased = settings.Preset == BudgetPreset.ValueBased;

            var tolerance = Tolerance(settings.Preset);
            var low = target * (1 - tolerance);
            var high = target * (1 + tolerance);

            // Native preset: the band is a hard edge, not a tolerance. No platinum list adds up to less than its
            // bottom or more than its top, so the tolerance never reaches past them (where the band is reachable).
            if (!valueBased)
            {
                if (bandLow.HasValue && target >= bandLow.Value) low = Math.Max(low, bandLow.Value);
                if (bandHigh.HasValue && target <= bandHigh.Value) high = Math.Min(high, bandHigh.Value);
                if (high < low) high = low;
            }

            var total = grades.Values.Sum(PointsOf);
            if (total >= low && total <= high) return;

            var reasonsByName = GoldReasons(targets, largeList);

            // Which achievements keep their value-based grade whatever the budget says.
            var pinned = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase); // api name -> how clear
            var exceptionLimit = valueBased ? ExceptionLimit : NativeLargeListExceptionLimit;
            // A list whose all-bronze floor already exceeds the band has no room left for any silver or gold, so, like a
            // large list, it keeps clearly earned grades (within the exception limit) instead of becoming all bronze.
            var floorLimited = bandHigh.HasValue && target > bandHigh.Value;
            if (valueBased || largeList || floorLimited)
            {
                foreach (var t in targets)
                {
                    var score = scoreByName[t.ApiName];
                    var grade = grades[t.ApiName];
                    if (grade == TrophyGrade.Gold && score >= goldCut + ClearMargin) pinned[t.ApiName] = score - goldCut;
                    // In a long list gold needs a stated reason (a capstone, a true ending, an extreme challenge); one that
                    // has it is deserved, so it keeps its gold even where the budget has nothing above the floor to give.
                    else if (!valueBased && grade == TrophyGrade.Gold && reasonsByName.ContainsKey(t.ApiName)) pinned[t.ApiName] = 0.0;
                    else if (grade == TrophyGrade.Silver && score >= silverCut + ClearMargin) pinned[t.ApiName] = score - silverCut;
                    // An achievement with a stated gold reason (capstone, ending...) is never "clearly bronze".
                    else if (valueBased && grade == TrophyGrade.Bronze && score < silverCut - ClearMargin && !reasonsByName.ContainsKey(t.ApiName)) pinned[t.ApiName] = silverCut - score;
                }

                GiveBackExceptionsBeyondTheLimit(targets, grades, reasonsByName, pinned, target, exceptionLimit);
            }

            var free = targets.Where(t => !pinned.ContainsKey(t.ApiName)).ToList();
            if (free.Count == 0) return;

            var pinnedPoints = targets.Where(t => pinned.ContainsKey(t.ApiName)).Sum(t => PointsOf(grades[t.ApiName]));
            // Value-based: the budget is only a guide, so it nudges to the nearest edge of its tolerance. Native: the target is
            // the median of real lists of this size, so a list that falls outside the tolerance is brought to the target.
            var goal = valueBased ? (total < low ? low : high) : target;
            var nFree = free.Count;
            var floor = BronzePoints * nFree;

            // Gold needs a stated reason where one is required (large lists, value-based preset). The exception:
            // a value-based list that would still sit far below its budget may promote its strongest remaining
            // achievements to gold, only as many as it takes to get back within the exception limit.
            var goldRequiresReason = largeList || valueBased;
            var reasonedFree = free.Count(t => reasonsByName.ContainsKey(t.ApiName));
            var goldCap = nFree;
            // Real packs of eight or more trophies have no golds at all (a ten-trophy pack is nearly always three silvers).
            if (isPack && n >= 8 && !valueBased) goldCap = 0;
            if (goldRequiresReason)
            {
                goldCap = reasonedFree;
                if (valueBased)
                {
                    var reachableWithReasonsOnly = pinnedPoints + GoldPoints * reasonedFree + SilverPoints * (nFree - reasonedFree);
                    var lowLimit = target * (1 - exceptionLimit);
                    if (reachableWithReasonsOnly < lowLimit)
                    {
                        var steps = (int)Math.Ceiling((lowLimit - reachableWithReasonsOnly) / (GoldPoints - SilverPoints));
                        goldCap = Math.Min(nFree, reasonedFree + steps);
                    }
                }
            }

            // The most the free achievements could add.
            var ceiling = GoldPoints * goldCap + SilverPoints * (nFree - goldCap);
            var extra = Math.Max(0.0, Math.Min(goal - pinnedPoints, ceiling) - floor);

            double Merit(AchievementScore s) => (reasonsByName.ContainsKey(s.ApiName) ? 10.0 : 0.0) + scoreByName[s.ApiName];
            var byMerit = free
                .OrderByDescending(Merit)
                .ThenBy(s => s.ApiName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            // The shape real lists have: the budget fixes how many points go above the floor, and the library's own
            // gold-versus-silver split for a list or pack of this size says how many golds and silvers that is. The
            // scores then decide which achievements get them.
            var bestGold = 0;
            var bestSilver = 0;
            var bestError = double.MaxValue;
            var gold0 = free.Count(t => grades[t.ApiName] == TrophyGrade.Gold);
            var silver0 = free.Count(t => grades[t.ApiName] == TrophyGrade.Silver);
            var extra0 = (GoldPoints - BronzePoints) * gold0 + (SilverPoints - BronzePoints) * silver0;
            var initialShare = extra0 > 0 ? (GoldPoints - BronzePoints) * gold0 / (double)extra0 : double.NaN;
            var goldShare = GoldExtraShare(n, isPack, initialShare);
            var goldIdeal = goldShare * extra / (GoldPoints - BronzePoints);
            var silverIdeal = (1 - goldShare) * extra / (SilverPoints - BronzePoints);

            // Every gold count is tried, so a list that started with no golds can still reach its
            // budget. Points decide first; among near-equal fits the mix closest to the scaled shape wins.
            for (var g = 0; g <= Math.Min(nFree, goldCap); g++)
            {
                var silvers = (int)Math.Round((extra - (GoldPoints - BronzePoints) * g) / (SilverPoints - BronzePoints));
                silvers = Math.Max(0, Math.Min(nFree - g, silvers));

                var points = floor + (GoldPoints - BronzePoints) * g + (SilverPoints - BronzePoints) * silvers;
                // Among exact fits the mix closest to the shape the scores suggested wins, silvers included, so a
                // squeezed list keeps a real middle of silvers instead of spending the whole budget on golds.
                var error = Math.Abs(points - (floor + extra)) + 0.001 * (Math.Abs(g - goldIdeal) + 0.5 * Math.Abs(silvers - silverIdeal));
                if (error < bestError) { bestError = error; bestGold = g; bestSilver = silvers; }
            }

            for (var i = 0; i < nFree; i++)
            {
                var s = byMerit[i];
                var grade = i < bestGold ? TrophyGrade.Gold : i < bestGold + bestSilver ? TrophyGrade.Silver : TrophyGrade.Bronze;
                if (grade == grades[s.ApiName]) continue;

                grades[s.ApiName] = grade;
                reasons[s.ApiName] = grade == TrophyGrade.Gold && reasonsByName.TryGetValue(s.ApiName, out var why)
                    ? "budget: " + why
                    : "budget";
            }

            // Say which grades were kept on value alone, so the reason in the data is honest.
            foreach (var name in pinned.Keys)
            {
                if (reasons.TryGetValue(name, out var existing) && existing != "budget" && !existing.StartsWith("budget:", StringComparison.Ordinal)) continue;
                reasons[name] = "clear value";
            }
        }

        /// <summary>
        /// Value-based preset: the exceptions are limited. If keeping every clearly deserved grade would leave the
        /// total more than the exception limit above the budget (even with everything else at bronze), the least clear
        /// silvers and golds are handed back to the budget; if it would be more than the limit below it, the least clear
        /// silvers are handed back so the strongest of them can be lifted. Clear bronzes always stay bronze.
        /// </summary>
        private static void GiveBackExceptionsBeyondTheLimit(
            List<AchievementScore> targets,
            Dictionary<string, TrophyGrade> grades,
            Dictionary<string, string> reasonsByName,
            Dictionary<string, double> pinned,
            int target,
            double exceptionLimit)
        {
            var highLimit = target * (1 + exceptionLimit);
            var lowLimit = target * (1 - exceptionLimit);

            for (var guard = 0; guard <= targets.Count; guard++)
            {
                var free = targets.Where(t => !pinned.ContainsKey(t.ApiName)).ToList();
                var pinnedPoints = targets.Where(t => pinned.ContainsKey(t.ApiName)).Sum(t => PointsOf(grades[t.ApiName]));

                var lowest = pinnedPoints + BronzePoints * free.Count;
                var highest = pinnedPoints + GoldPoints * free.Count;

                string leastClear = null;
                if (lowest > highLimit)
                {
                    // Too generous: hand back the least clear silver or gold.
                    leastClear = pinned.Where(p => grades[p.Key] != TrophyGrade.Bronze).OrderBy(p => p.Value).Select(p => p.Key).FirstOrDefault();
                }
                else if (highest < lowLimit)
                {
                    // Too stingy. A value-based list that would sit far below its budget may promote its strongest
                    // remaining achievements to gold (no stated reason needed, only as many as it takes), so the free
                    // ones count as able to reach gold.

                    // Hand back the least clear silver. Clearly trivial bronzes are never handed back: lifting them would
                    // be exactly the abundance of undeserved grades this preset exists to avoid.
                    leastClear = pinned.Where(p => grades[p.Key] == TrophyGrade.Silver).OrderBy(p => p.Value).Select(p => p.Key).FirstOrDefault();
                }

                if (leastClear == null) return;
                pinned.Remove(leastClear);
            }
        }

        // ---------------------------------------------------------------------------------
        // Case B: fill-ins next to native grades. Budget ignored.
        // ---------------------------------------------------------------------------------
        private static List<TrophyEstimate> EstimateFillIns(
            List<AchievementScore> targets,
            List<AchievementScore> allScores,
            IDictionary<string, TrophyGrade> natives,
            Dictionary<string, double> effective,
            Dictionary<string, string> goldReasons,
            Dictionary<string, double> otherPercentiles,
            GameScoring game)
        {
            // 1. Cuts learned from the native grades, on the model's value score.
            var valuePoints = allScores
                .Where(s => natives.ContainsKey(s.ApiName))
                .Select(s => new KeyedGrade(effective[s.ApiName], natives[s.ApiName]))
                .ToList();
            var valueCuts = FitOrPrior(valuePoints, natives.Values.ToList());

            // 2. Cuts learned on the other platform's value rank, where enough achievements
            //    exist on both platforms to learn that game's mapping.
            var rankPoints = allScores
                .Where(s => natives.ContainsKey(s.ApiName) && otherPercentiles.ContainsKey(s.ApiName))
                .Select(s => new KeyedGrade(otherPercentiles[s.ApiName], natives[s.ApiName]))
                .ToList();
            var rankCuts = rankPoints.Count >= MinNativesForFit ? FitCuts(rankPoints) : null;

            var estimates = new List<TrophyEstimate>();
            foreach (var s in targets)
            {
                goldReasons.TryGetValue(s.ApiName, out var goldReason);

                double key;
                Cuts cuts;
                string source;
                if (rankCuts != null && otherPercentiles.TryGetValue(s.ApiName, out var percentile))
                {
                    key = percentile;
                    cuts = rankCuts;
                    source = "fill-in (other platform)";
                }
                else
                {
                    key = effective[s.ApiName];
                    cuts = valueCuts;
                    source = "fill-in";
                }

                var grade = GradeFor(key, cuts.Silver, cuts.Gold, goldReason, out var why);
                estimates.Add(new TrophyEstimate
                {
                    ApiName = s.ApiName,
                    Grade = grade,
                    Reason = grade == TrophyGrade.Gold ? source + ": " + why : source
                });
            }

            return estimates;
        }

        private static Cuts FitOrPrior(List<KeyedGrade> points, List<TrophyGrade> nativeGrades)
        {
            if (points.Count >= MinNativesForFit) return FitCuts(points);

            // Too few anchors to fit: use the default cuts. The native grade mix is a prior, not
            // a quota, so it only moves the cuts when it is clearly lopsided.
            var cuts = new Cuts { Silver = DefaultSilverCut, Gold = DefaultGoldCut };
            if (nativeGrades.Count >= 2)
            {
                var goldShare = nativeGrades.Count(g => g == TrophyGrade.Gold) / (double)nativeGrades.Count;
                var bronzeShare = nativeGrades.Count(g => g == TrophyGrade.Bronze) / (double)nativeGrades.Count;
                if (goldShare >= 0.6) { cuts.Gold -= 0.10; cuts.Silver -= 0.10; }
                else if (bronzeShare >= 0.9) { cuts.Gold += 0.05; cuts.Silver += 0.05; }
            }

            return cuts;
        }

        internal sealed class Cuts
        {
            public double Silver { get; set; }
            public double Gold { get; set; }
        }

        internal struct KeyedGrade
        {
            public KeyedGrade(double key, TrophyGrade grade)
            {
                Key = key;
                Grade = grade;
            }

            public double Key { get; }
            public TrophyGrade Grade { get; }
        }

        /// <summary>
        /// The silver and gold cuts that misclassify the fewest anchors. Ties go to the cuts closest
        /// to the defaults, so a thin anchor set does not swing the mapping.
        /// </summary>
        internal static Cuts FitCuts(IList<KeyedGrade> points)
        {
            var keys = points.Select(p => p.Key).Distinct().OrderBy(k => k).ToList();
            var candidates = new List<double> { 0.0 };
            for (var i = 0; i + 1 < keys.Count; i++) candidates.Add((keys[i] + keys[i + 1]) / 2.0);
            candidates.Add(1.01);

            if (candidates.Count > 48)
            {
                var step = candidates.Count / 48.0;
                candidates = Enumerable.Range(0, 48).Select(i => candidates[(int)(i * step)]).Distinct().ToList();
            }

            Cuts best = null;
            var bestErrors = int.MaxValue;
            var bestDistance = double.MaxValue;
            foreach (var silver in candidates)
            {
                foreach (var gold in candidates)
                {
                    if (gold < silver) continue;

                    var errors = 0;
                    foreach (var p in points)
                    {
                        var predicted = p.Key >= gold ? TrophyGrade.Gold : p.Key >= silver ? TrophyGrade.Silver : TrophyGrade.Bronze;
                        if (predicted != p.Grade) errors++;
                    }

                    var distance = Math.Abs(silver - DefaultSilverCut) + Math.Abs(gold - DefaultGoldCut);
                    if (errors < bestErrors || (errors == bestErrors && distance < bestDistance))
                    {
                        bestErrors = errors;
                        bestDistance = distance;
                        best = new Cuts { Silver = silver, Gold = gold };
                    }
                }
            }

            return best ?? new Cuts { Silver = DefaultSilverCut, Gold = DefaultGoldCut };
        }
    }
}
