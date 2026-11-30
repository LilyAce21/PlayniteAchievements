using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using PlayniteAchievements.Services.Estimation;
using System;
using System.Collections.Generic;
using System.Linq;

namespace PlayniteAchievements.Services.Estimation.Tests
{
    [TestClass]
    public class EstimationTests
    {
        private static AchievementScore Score(string id, int difficulty = 3, AchievementKind kind = AchievementKind.StoryMilestone,
            GamePhase phase = GamePhase.Mid, bool capstone = false, string series = null, int position = 0, double confidence = 1.0, string category = null)
        {
            return new AchievementScore
            {
                ApiName = id, Difficulty = difficulty, Kind = kind, Phase = phase, IsCapstone = capstone,
                SeriesId = series, SeriesPosition = position, Confidence = confidence, Category = category
            };
        }

        private static List<AchievementScore> Spread(int count)
        {
            // A believable mix: mostly easy and mid, a few hard ones, one capstone.
            var list = new List<AchievementScore>();
            for (var i = 0; i < count; i++)
            {
                var t = i / (double)Math.Max(1, count - 1);
                list.Add(Score("ach" + i,
                    difficulty: 1 + (int)Math.Round(t * 4),
                    kind: t < 0.1 ? AchievementKind.Tutorial : t < 0.6 ? AchievementKind.StoryMilestone : t < 0.9 ? AchievementKind.Boss : AchievementKind.Challenge,
                    phase: t < 0.33 ? GamePhase.Early : t < 0.66 ? GamePhase.Mid : GamePhase.Late,
                    capstone: i == count - 1));
            }

            return list;
        }

        private static int Points(IEnumerable<TrophyEstimate> estimates) =>
            estimates.Sum(e => e.Grade == TrophyGrade.Gold ? 90 : e.Grade == TrophyGrade.Silver ? 30 : 15);

        // ------------------------------------------------------------------ guard

        [TestMethod]
        public void Guard_DropsEstimatesThatHaveNativeData()
        {
            var estimates = new[] { "a", "b", "c" };
            var native = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "B" };
            var writable = NativeWinsGuard.FilterWritable(estimates, e => e, native);
            CollectionAssert.AreEqual(new[] { "a", "c" }, writable);
        }

        [TestMethod]
        public void Guard_ListsEstimatesMadeStaleByNativeArrival()
        {
            var stale = NativeWinsGuard.StaleEstimates(new[] { "a", "b" }, new HashSet<string> { "b", "z" });
            CollectionAssert.AreEqual(new[] { "b" }, stale);
        }

        [TestMethod]
        public void Trophies_NeverGenerateForNativeAchievements()
        {
            var input = new TrophyEstimationInput { Scores = Spread(12) };
            input.NativeGrades["ach3"] = TrophyGrade.Bronze;
            input.NativeGrades["ach11"] = TrophyGrade.Gold;
            input.Targets = new HashSet<string> { "ach3", "ach4", "ach5" };

            var names = TrophyGradeEstimator.Estimate(input).Select(e => e.ApiName).ToList();
            CollectionAssert.DoesNotContain(names, "ach3");
            CollectionAssert.DoesNotContain(names, "ach11");
            CollectionAssert.Contains(names, "ach4");
        }

        [TestMethod]
        public void Gamerscore_NeverGenerateForNativeAchievements()
        {
            var input = new GamerscoreEstimationInput { Scores = Spread(10) };
            input.NativeValues["ach2"] = 50;
            var names = GamerscoreEstimator.Estimate(input).Select(e => e.ApiName).ToList();
            CollectionAssert.DoesNotContain(names, "ach2");
            Assert.AreEqual(9, names.Count);
        }

        // ------------------------------------------------------------------ trophies

        [TestMethod]
        public void Trophies_SmallListLandsNearNativeBudgetAndIsGoldHeavy()
        {
            // A Short Hike: 11 gold + 1 silver = 1,020 points.
            var estimates = TrophyGradeEstimator.Estimate(new TrophyEstimationInput { Scores = Spread(12) });
            var points = Points(estimates);

            Assert.IsTrue(points >= 940 && points <= 1090, "points were " + points);
            Assert.IsTrue(estimates.Count(e => e.Grade == TrophyGrade.Gold) >= 9);
        }

        [TestMethod]
        public void Trophies_HigherValueNeverGetsALowerGradeExceptForAReasonedGold()
        {
            var scores = Spread(40);
            var estimates = TrophyGradeEstimator.Estimate(new TrophyEstimationInput { Scores = scores })
                .ToDictionary(e => e.ApiName);
            var game = new GameScoring();
            var value = scores.ToDictionary(s => s.ApiName, s => ValueScoring.Effective(s, game));

            foreach (var a in scores)
            {
                foreach (var b in scores)
                {
                    if (value[a.ApiName] <= value[b.ApiName] + 1e-9) continue; // only strictly higher value

                    var ga = estimates[a.ApiName];
                    var gb = estimates[b.ApiName];
                    if (ga.Grade >= gb.Grade) continue;

                    // The one allowed inversion: the lower item is gold because it has a stated reason
                    // (gold requires one) while the higher item has none and drops to silver.
                    var allowed = gb.Reason != "budget" && gb.Reason != "value" && gb.Reason != "no gold reason";
                    Assert.IsTrue(allowed, a.ApiName + " (" + value[a.ApiName] + ", " + ga.Grade + ") vs " + b.ApiName + " (" + value[b.ApiName] + ", " + gb.Grade + ", " + gb.Reason + ")");
                }
            }
        }

        [TestMethod]
        public void Trophies_GoldWithoutAReasonDropsToSilver()
        {
            // High scores everywhere but nothing marks a capstone, ending or hard challenge.
            var scores = Enumerable.Range(0, 80)
                .Select(i => Score("x" + i, difficulty: 4, kind: AchievementKind.Boss, phase: GamePhase.Late))
                .ToList();
            var estimates = TrophyGradeEstimator.Estimate(new TrophyEstimationInput { Scores = scores });
            Assert.AreEqual(0, estimates.Count(e => e.Grade == TrophyGrade.Gold));
        }

        [TestMethod]
        public void Trophies_LargeListIsBronzeDominantWithGoldOnlyForRealCapstones()
        {
            // 300 mostly easy achievements, one end-of-story capstone, one extreme challenge, and a
            // pile of merely "hard" challenges that must not earn gold at this size.
            var scores = Enumerable.Range(0, 300)
                .Select(i => Score("lvl" + i, difficulty: 1 + i % 3, kind: AchievementKind.Collectible, phase: GamePhase.Mid))
                .ToList();
            scores[299] = Score("lvl299", difficulty: 4, kind: AchievementKind.StoryMilestone, phase: GamePhase.Late, capstone: true);
            scores[298] = Score("lvl298", difficulty: 5, kind: AchievementKind.Challenge, phase: GamePhase.Late);
            for (var i = 200; i < 230; i++) scores[i] = Score("lvl" + i, difficulty: 4, kind: AchievementKind.Challenge, phase: GamePhase.Late);

            var estimates = TrophyGradeEstimator.Estimate(new TrophyEstimationInput { Scores = scores }).ToDictionary(e => e.ApiName);

            Assert.IsTrue(estimates.Values.Count(e => e.Grade == TrophyGrade.Bronze) > 150);
            Assert.AreEqual(TrophyGrade.Gold, estimates["lvl299"].Grade);
            // The budget at this size leaves room for about one gold; the capstone gets it and the
            // extreme challenge is next in line.
            Assert.IsTrue(estimates["lvl298"].Grade >= TrophyGrade.Silver);
            Assert.IsTrue(Enumerable.Range(200, 30).All(i => estimates["lvl" + i].Grade != TrophyGrade.Gold));
        }

        [TestMethod]
        public void Trophies_SmallListGoldsGoToTheBestJustifiedTrophies()
        {
            // 17 strong bosses with no special reason, plus a capstone, a true ending and an extreme
            // challenge whose raw value scores are lower. The budget needs about ten golds.
            var scores = Enumerable.Range(0, 17)
                .Select(i => Score("boss" + i, difficulty: 4, kind: AchievementKind.Boss, phase: GamePhase.Late))
                .ToList();
            scores.Add(Score("capstone", difficulty: 1, kind: AchievementKind.Tutorial, phase: GamePhase.Early, capstone: true));
            scores.Add(Score("ending", difficulty: 1, kind: AchievementKind.TrueEnding, phase: GamePhase.Early));
            scores.Add(Score("extreme", difficulty: 5, kind: AchievementKind.Optional, phase: GamePhase.Early));

            var estimates = TrophyGradeEstimator.Estimate(new TrophyEstimationInput { Scores = scores }).ToDictionary(e => e.ApiName);

            Assert.AreEqual(TrophyGrade.Gold, estimates["capstone"].Grade);
            Assert.AreEqual(TrophyGrade.Gold, estimates["ending"].Grade);
            Assert.AreEqual(TrophyGrade.Gold, estimates["extreme"].Grade);
            Assert.IsTrue(estimates["capstone"].Reason.Contains("capstone"));
        }

        [TestMethod]
        public void Trophies_SilverAndGoldShareTightensSmoothlyWithListSize()
        {
            double Share(int n)
            {
                var estimates = TrophyGradeEstimator.Estimate(new TrophyEstimationInput { Scores = Spread(n) });
                return estimates.Count(e => e.Grade != TrophyGrade.Bronze) / (double)n;
            }

            // Past the point where the all-bronze floor meets the band the list is a base game plus packs: the
            // share of silver and gold may rise a little while the headroom builds, but never jumps ...
            var previous = Share(70);
            for (var n = 80; n <= 300; n += 10)
            {
                var share = Share(n);
                Assert.IsTrue(Math.Abs(share - previous) <= 0.20, "share jumped from " + previous + " to " + share + " at n=" + n);
                previous = share;
            }

            // ... and once the headroom has peaked a long list holds a steady mix (a base game plus packs keeps its
            // share of silver and gold) that stays bronze-dominant, with golds only a few percent of the list.
            Assert.IsTrue(Share(300) <= Share(130) + 0.05, "the mix does not keep loosening past the peak");
            Assert.IsTrue(Share(300) < 0.35, "a 300-trophy list is bronze-dominant: " + Share(300));
            var big = TrophyGradeEstimator.Estimate(new TrophyEstimationInput { Scores = Spread(300) });
            Assert.IsTrue(big.Count(e => e.Grade == TrophyGrade.Gold) <= 300 * 0.04, "golds stay rare in a long list");
        }

        [TestMethod]
        public void Trophies_BudgetTargetIsContinuousAndRisesWithTheList()
        {
            var settings = new EstimationSettings();
            var previous = TrophyGradeEstimator.BudgetTarget(1, settings);
            for (var n = 2; n <= 400; n++)
            {
                var target = TrophyGradeEstimator.BudgetTarget(n, settings);
                Assert.IsTrue(target >= previous, "target fell at n=" + n);
                Assert.IsTrue(target - previous <= 90, "target jumped by " + (target - previous) + " at n=" + n);
                previous = target;
            }

            // Past the point where the floor exceeds the band, a base list's target is the floor: the one native base list
            // past 70 trophies in the user's library (96 trophies) adds up to exactly 15 per trophy.
            Assert.AreEqual(15 * 400, TrophyGradeEstimator.BudgetTarget(400, settings));
            Assert.AreEqual(15 * 96, TrophyGradeEstimator.BudgetTarget(96, settings));

            // The headroom is still available for a library that shows one.
            var generous = new EstimationSettings { TrophyHeadroomAtPeak = 0.30 };
            Assert.AreEqual((int)Math.Round(15 * 400 * 1.3), TrophyGradeEstimator.BudgetTarget(400, generous));
        }

        [TestMethod]
        public void Trophies_BudgetTargetStaysInsideTheNativeBandUntilTheFloorTakesOver()
        {
            var settings = new EstimationSettings();
            // Every platinum list in the user's library adds up to between 960 and 1,050, whatever its size.
            for (var n = 12; n <= 70; n++)
            {
                var target = TrophyGradeEstimator.BudgetTarget(n, settings);
                Assert.IsTrue(target >= 960 && target <= 1050, "n=" + n + ": target " + target + " is outside the band");
            }

            Assert.IsTrue(TrophyGradeEstimator.BudgetTarget(15, settings) < TrophyGradeEstimator.BudgetTarget(45, settings), "small lists sit lower in the band");
            Assert.AreEqual(1050, TrophyGradeEstimator.BudgetTarget(55, settings));
            Assert.AreEqual(1050, TrophyGradeEstimator.BudgetTarget(70, settings), "the floor meets the top of the band at 70 trophies, with no jump");
        }

        [TestMethod]
        public void Trophies_NativePresetListsOfRealSizesLandInsideTheBand()
        {
            foreach (var n in new[] { 12, 14, 16, 20, 25, 30, 33, 40, 50, 55, 60, 70 })
            {
                var total = Points(TrophyGradeEstimator.Estimate(new TrophyEstimationInput { Scores = Spread(n) }));
                Assert.IsTrue(total >= 960 && total <= 1050, "n=" + n + ": total " + total + " is outside 960-1,050");
            }
        }

        [TestMethod]
        public void Trophies_MidSizeListKeepsAMiddleOfSilversNotJustGolds()
        {
            var estimates = TrophyGradeEstimator.Estimate(new TrophyEstimationInput { Scores = Spread(50) });
            Assert.IsTrue(estimates.Count(e => e.Grade == TrophyGrade.Silver) >= 3, "a squeezed list keeps silvers");
            Assert.IsTrue(estimates.Count(e => e.Grade == TrophyGrade.Gold) <= 5, "and only a few golds");
        }

        [TestMethod]
        public void Trophies_ListBelowTheSmallListLimitIsGradedOnValueNotBudget()
        {
            // Nine trophies can never reach a platinum list's 960 (nine golds are 810), so milestones decide.
            var estimates = TrophyGradeEstimator.Estimate(new TrophyEstimationInput { Scores = Spread(9) });
            Assert.IsTrue(Points(estimates) < 600, "the budget did not drag a tiny list toward the band: " + Points(estimates));
            Assert.IsTrue(estimates.Select(e => e.Grade).Distinct().Count() >= 2, "a tiny list still has variety");
            Assert.AreEqual(TrophyGrade.Gold, estimates.Single(e => e.ApiName == "ach8").Grade, "the capstone still earns gold");
        }

        [TestMethod]
        public void Trophies_TinyListThatValueAloneWouldMakeAllBronzeGetsItsBestJustifiedTrophyLifted()
        {
            var scores = Enumerable.Range(0, 6).Select(i => Score("t" + i, difficulty: 1, kind: AchievementKind.Tutorial, phase: GamePhase.Early)).ToList();
            var estimates = TrophyGradeEstimator.Estimate(new TrophyEstimationInput { Scores = scores });
            Assert.AreEqual(1, estimates.Count(e => e.Grade != TrophyGrade.Bronze), "exactly one trophy is lifted");
            Assert.IsTrue(estimates.Single(e => e.Grade != TrophyGrade.Bronze).Reason.StartsWith("small list"));
        }

        [TestMethod]
        public void Trophies_DlcAndUpdatePacksAreBudgetedOnTheirOwn()
        {
            var scores = Spread(50);
            var kinds = new Dictionary<string, CategoryKind>(StringComparer.OrdinalIgnoreCase);
            foreach (var pack in new[] { Tuple.Create("DLC1", 10, CategoryKind.Dlc), Tuple.Create("DLC2", 10, CategoryKind.Dlc), Tuple.Create("Patch", 5, CategoryKind.Update) })
            {
                for (var i = 0; i < pack.Item2; i++)
                {
                    scores.Add(Score(pack.Item1 + "_" + i, difficulty: 1 + i % 5, kind: i == pack.Item2 - 1 ? AchievementKind.Boss : AchievementKind.StoryMilestone, phase: GamePhase.Mid, category: pack.Item1));
                }

                kinds[pack.Item1] = pack.Item3;
            }

            var estimates = TrophyGradeEstimator.Estimate(new TrophyEstimationInput { Scores = scores, Game = new GameScoring { CategoryKinds = kinds } });
            int Total(Func<string, bool> inGroup) => Points(estimates.Where(e => inGroup(e.ApiName)).ToList());

            Assert.AreEqual(1050, Total(n => n.StartsWith("ach")), "the base game fills its own band");
            Assert.IsTrue(Total(n => n.StartsWith("DLC1_")) >= 180 && Total(n => n.StartsWith("DLC1_")) <= 210, "a ten-trophy pack lands near 195: " + Total(n => n.StartsWith("DLC1_")));
            Assert.IsTrue(Total(n => n.StartsWith("DLC2_")) >= 180 && Total(n => n.StartsWith("DLC2_")) <= 210);
            var patch = Total(n => n.StartsWith("Patch_"));
            Assert.IsTrue(patch >= 150 && patch <= 195, "a five-trophy update lands near the 170 or so real five-trophy packs have: " + patch);
        }

        [TestMethod]
        public void Trophies_PackBudgetRisesToTheLimitAndNeverFallsBelowTheFloor()
        {
            var settings = new EstimationSettings();
            var previous = 0;
            for (var m = 1; m <= 60; m++)
            {
                var target = TrophyGradeEstimator.PackBudgetTarget(m, settings);
                Assert.IsTrue(target >= previous, "pack target fell at " + m);
                Assert.IsTrue(target >= 15 * m, "never below the all-bronze floor at " + m);
                previous = target;
            }

            Assert.AreEqual(45, TrophyGradeEstimator.PackBudgetTarget(3, settings));
            Assert.AreEqual(195, TrophyGradeEstimator.PackBudgetTarget(10, settings));
            Assert.AreEqual(195, TrophyGradeEstimator.PackBudgetTarget(13, settings));
            Assert.AreEqual(405, TrophyGradeEstimator.PackBudgetTarget(27, settings));
        }

        [TestMethod]
        public void Trophies_ListsOfTheSameSizeAreNotAllGradedTheSameWay()
        {
            // Native lists are not a fixed table: at 40 to 55 trophies and 1,050 points the user's library has 2 gold and
            // 10 silver, 3 and 5, 1 and 15, 3 and 13 and more. The content of the list decides where it falls.
            List<AchievementScore> Make(string tag, Func<int, AchievementScore> make) => Enumerable.Range(0, 50).Select(make).ToList();
            var shapes = new List<List<AchievementScore>>
            {
                Make("easy", i => Score("e" + i, difficulty: 1, kind: AchievementKind.Collectible, phase: GamePhase.Early)),
                Make("mixed", i => Score("m" + i, difficulty: 1 + i % 5, kind: i % 7 == 0 ? AchievementKind.Boss : AchievementKind.StoryMilestone, phase: (GamePhase)(i % 3))),
                Make("hard", i => Score("h" + i, difficulty: 4 + i % 2, kind: i % 2 == 0 ? AchievementKind.Boss : AchievementKind.Challenge, phase: GamePhase.Late)),
                Make("story", i => Score("s" + i, difficulty: 2 + i % 2, kind: AchievementKind.StoryMilestone, phase: (GamePhase)(i % 3), capstone: i == 49)),
            };

            var outcomes = shapes
                .Select(scores =>
                {
                    var estimates = TrophyGradeEstimator.Estimate(new TrophyEstimationInput { Scores = scores });
                    return new { Total = Points(estimates), Gold = estimates.Count(e => e.Grade == TrophyGrade.Gold), Silver = estimates.Count(e => e.Grade == TrophyGrade.Silver) };
                })
                .ToList();

            Assert.IsTrue(outcomes.Select(o => o.Gold + "/" + o.Silver).Distinct().Count() >= 3, "different content gives different gold and silver counts: " + string.Join(" | ", outcomes.Select(o => o.Total + " " + o.Gold + "G " + o.Silver + "S")));
            Assert.IsTrue(outcomes.Select(o => o.Total).Distinct().Count() >= 2, "and different totals");
            Assert.IsTrue(outcomes.All(o => o.Total >= 1005 && o.Total <= 1050), "all inside what real 50-trophy lists reach (1,005 to 1,050)");
            Assert.IsTrue(outcomes.All(o => o.Gold >= 1 && o.Gold <= 3), "golds stay in the real 1 to 3");
        }

        [TestMethod]
        public void Trophies_TheSameListAlwaysGetsTheSameGrades()
        {
            var scores = Spread(40);
            var first = TrophyGradeEstimator.Estimate(new TrophyEstimationInput { Scores = scores }).Select(e => e.ApiName + ":" + e.Grade).ToList();
            var second = TrophyGradeEstimator.Estimate(new TrophyEstimationInput { Scores = Spread(40) }).Select(e => e.ApiName + ":" + e.Grade).ToList();
            CollectionAssert.AreEqual(first, second);
        }

        [TestMethod]
        public void Trophies_SmallListsAlsoSpreadInsideTheRealRange()
        {
            var easy = Enumerable.Range(0, 20).Select(i => Score("e" + i, difficulty: 1, kind: AchievementKind.Collectible, phase: GamePhase.Early)).ToList();
            var hard = Enumerable.Range(0, 20).Select(i => Score("h" + i, difficulty: 4 + i % 2, kind: i % 2 == 0 ? AchievementKind.Boss : AchievementKind.Challenge, phase: GamePhase.Late)).ToList();

            var easyTotal = Points(TrophyGradeEstimator.Estimate(new TrophyEstimationInput { Scores = easy }));
            var hardTotal = Points(TrophyGradeEstimator.Estimate(new TrophyEstimationInput { Scores = hard }));

            Assert.IsTrue(easyTotal >= 960 && hardTotal <= 1050, "both inside the band");
            Assert.IsTrue(hardTotal > easyTotal, "a list of hard achievements sits higher in the band than a list of easy ones: " + easyTotal + " vs " + hardTotal);
        }

        [TestMethod]
        public void Trophies_PackBudgetLeansWithTheContentButStaysInTheRealRange()
        {
            var settings = new EstimationSettings();
            Assert.AreEqual(195, TrophyGradeEstimator.PackBudgetTarget(10, settings));
            Assert.IsTrue(TrophyGradeEstimator.PackBudgetTarget(10, settings, -1) < 195, "a thin ten-trophy pack can sit lower (real ones: 165)");
            Assert.IsTrue(TrophyGradeEstimator.PackBudgetTarget(10, settings, -1) >= 150, "but never below the floor");
            Assert.AreEqual(195, TrophyGradeEstimator.PackBudgetTarget(10, settings, 1), "and none is above the pack limit");
            Assert.IsTrue(TrophyGradeEstimator.PackBudgetTarget(5, settings, 1) > TrophyGradeEstimator.PackBudgetTarget(5, settings, -1), "a five-trophy pack ranges with its content");
        }

        // ---- value-based preset: the budget is a strong guide, with exceptions where value is clear ----

        private static EstimationSettings Strict => new EstimationSettings { Preset = BudgetPreset.Native };
        private static EstimationSettings Guided => new EstimationSettings { Preset = BudgetPreset.ValueBased };

        private static Dictionary<string, TrophyEstimate> Grade(List<AchievementScore> scores, EstimationSettings settings) =>
            TrophyGradeEstimator.Estimate(new TrophyEstimationInput { Scores = scores, Settings = settings }).ToDictionary(e => e.ApiName);

        [TestMethod]
        public void ValueBased_SmallListKeepsClearlyTrivialBronzesWhereStrictBudgetPromotesThem()
        {
            // Six strong bosses and six tutorials, no capstone or ending: nothing here justifies an abundance of golds.
            var scores = Enumerable.Range(0, 6).Select(i => Score("boss" + i, difficulty: 4, kind: AchievementKind.Boss, phase: GamePhase.Late)).ToList();
            scores.AddRange(Enumerable.Range(0, 6).Select(i => Score("tut" + i, difficulty: 1, kind: AchievementKind.Tutorial, phase: GamePhase.Early)));

            var strict = Grade(scores, Strict);
            var guided = Grade(scores, Guided);

            Assert.IsTrue(strict.Values.Any(e => e.Grade != TrophyGrade.Bronze && e.ApiName.StartsWith("tut")), "the strict budget lifts tutorials to hit its target");
            Assert.IsTrue(Enumerable.Range(0, 6).All(i => guided["tut" + i].Grade == TrophyGrade.Bronze), "clearly trivial achievements stay bronze");
            Assert.IsTrue(guided.Values.Count(e => e.Grade == TrophyGrade.Gold) < strict.Values.Count(e => e.Grade == TrophyGrade.Gold), "far fewer golds than the strict budget");
            Assert.IsTrue(guided.Values.Where(e => e.Grade == TrophyGrade.Gold).All(e => e.ApiName.StartsWith("boss")), "golds only go to the strongest achievements");
            Assert.IsTrue(Points(guided.Values) < Points(strict.Values));
        }

        [TestMethod]
        public void ValueBased_LargeListKeepsClearSilversWhereStrictBudgetForcesBronze()
        {
            // 220 trophies: forty of them clearly deserve silver. The value-based preset keeps every one; the native
            // preset keeps them too while they fit its allowance, and both stay inside their exception limits.
            var scores = Enumerable.Range(0, 220)
                .Select(i => Score("lvl" + i, difficulty: 1 + i % 2, kind: AchievementKind.Collectible, phase: GamePhase.Mid))
                .ToList();
            for (var i = 0; i < 40; i++) scores[i] = Score("lvl" + i, difficulty: 4, kind: AchievementKind.Boss, phase: GamePhase.Late);

            var strict = Grade(scores, Strict);
            var guided = Grade(scores, Guided);
            var target = TrophyGradeEstimator.BudgetTarget(220, new EstimationSettings());

            Assert.IsTrue(Enumerable.Range(0, 40).All(i => guided["lvl" + i].Grade == TrophyGrade.Silver), "all forty clear silvers are kept");
            // The native preset's allowance is 15% over a floor-sized budget (495 points here): thirty-three silvers' worth.
            Assert.IsTrue(Enumerable.Range(0, 40).Count(i => strict["lvl" + i].Grade >= TrophyGrade.Silver) >= 30, "and the native preset keeps most of them, within its allowance");
            Assert.IsTrue(Points(guided.Values) <= target * 1.25 + 1, "value-based exceptions stay within their limit");
            Assert.IsTrue(Points(strict.Values) <= target * 1.15 + 1, "native exceptions stay within the tighter limit");
        }

        [TestMethod]
        public void ValueBased_ExceptionsAreLimitedSoTheBudgetStaysAGuide()
        {
            // Sixty achievements that all clearly deserve silver would total far past the budget.
            var scores = Enumerable.Range(0, 60).Select(i => Score("b" + i, difficulty: 4, kind: AchievementKind.Boss, phase: GamePhase.Late)).ToList();

            var guided = Grade(scores, Guided);
            var target = TrophyGradeEstimator.BudgetTarget(60, new EstimationSettings());
            var total = Points(guided.Values);

            Assert.IsTrue(total <= target * 1.25 + 1, "total " + total + " vs target " + target);
            // A 60-trophy list's band leaves room for only about ten silvers; the exceptions stretch that, within the limit.
            Assert.IsTrue(guided.Values.Count(e => e.Grade == TrophyGrade.Silver) >= 20, "still plenty of silvers; it is a guide, not a rule");
            Assert.IsTrue(guided.Values.Any(e => e.Grade == TrophyGrade.Bronze), "the least clear ones were given back to the budget");
        }

        [TestMethod]
        public void ValueBased_ACapstoneIsNeverTreatedAsClearlyBronze()
        {
            var scores = Enumerable.Range(0, 11).Select(i => Score("x" + i, difficulty: 2, kind: AchievementKind.Collectible, phase: GamePhase.Mid)).ToList();
            scores.Add(Score("end", difficulty: 1, kind: AchievementKind.Tutorial, phase: GamePhase.Early, capstone: true));

            var guided = Grade(scores, Guided);

            Assert.AreEqual(TrophyGrade.Gold, guided["end"].Grade, "the capstone still earns the budget's gold");
        }

        [TestMethod]
        public void ValueBased_StillMovesTowardTheBudgetAtEverySize()
        {
            foreach (var n in new[] { 12, 20, 40, 100, 200 })
            {
                var guided = Grade(Spread(n), Guided);
                var target = TrophyGradeEstimator.BudgetTarget(n, new EstimationSettings());
                var total = Points(guided.Values);

                Assert.IsTrue(total >= target * 0.60 && total <= target * 1.25 + 1,
                    "n=" + n + ": total " + total + " is too far from the target " + target);
            }
        }

        [TestMethod]
        public void NativePreset_IsUnchangedByTheValueBasedRework()
        {
            foreach (var n in new[] { 12, 40, 100 })
            {
                var strict = Grade(Spread(n), Strict);
                var target = TrophyGradeEstimator.BudgetTarget(n, new EstimationSettings());
                var total = Points(strict.Values);
                // A long list may carry clearly earned grades past its budget, up to 15%.
                var allowance = n >= TrophyGradeEstimator.LargeListThreshold ? 0.15 : 0.06;
                Assert.IsTrue(Math.Abs(total - target) <= target * allowance, "n=" + n + ": strict total " + total + " vs target " + target);
            }
        }

        [TestMethod]
        public void Trophies_UniformSetIsAllBronze()
        {
            var scores = Enumerable.Range(0, 30).Select(i => Score("cat" + i, difficulty: 1)).ToList();
            var input = new TrophyEstimationInput { Scores = scores, Game = new GameScoring { IsUniformSet = true } };
            var estimates = TrophyGradeEstimator.Estimate(input);
            Assert.AreEqual(30, estimates.Count);
            Assert.IsTrue(estimates.All(e => e.Grade == TrophyGrade.Bronze));
        }

        [TestMethod]
        public void Trophies_ValueBasedPresetGivesSmallListsMoreVariety()
        {
            var native = TrophyGradeEstimator.Estimate(new TrophyEstimationInput { Scores = Spread(12) });
            var valueBased = TrophyGradeEstimator.Estimate(new TrophyEstimationInput
            {
                Scores = Spread(12),
                Settings = new EstimationSettings { Preset = BudgetPreset.ValueBased }
            });

            Assert.IsTrue(valueBased.Select(e => e.Grade).Distinct().Count() >= native.Select(e => e.Grade).Distinct().Count());
            Assert.IsTrue(Points(valueBased) <= Points(native));
        }

        [TestMethod]
        public void Trophies_PlatinumIsNeverProduced()
        {
            var estimates = TrophyGradeEstimator.Estimate(new TrophyEstimationInput { Scores = Spread(25) });
            Assert.IsTrue(estimates.All(e => e.TrophyType == "bronze" || e.TrophyType == "silver" || e.TrophyType == "gold"));
        }

        [TestMethod]
        public void Trophies_FillInsIgnoreTheBudgetAndFollowNativeGrades()
        {
            // Hollow Knight style: natives are mostly bronze, fill-ins should not be dragged to ~1,000 points.
            var scores = Spread(40);
            var input = new TrophyEstimationInput { Scores = scores };
            for (var i = 0; i < 25; i++)
            {
                input.NativeGrades[scores[i].ApiName] = scores[i].Difficulty >= 4 ? TrophyGrade.Silver : TrophyGrade.Bronze;
            }

            var estimates = TrophyGradeEstimator.Estimate(input);
            Assert.AreEqual(15, estimates.Count);
            Assert.IsTrue(estimates.All(e => !input.NativeGrades.ContainsKey(e.ApiName)));
            Assert.IsTrue(estimates.All(e => e.Reason.StartsWith("fill-in")));
        }

        [TestMethod]
        public void Trophies_FillInsLearnMappingFromTheOtherPlatform()
        {
            var scores = Spread(30);
            var input = new TrophyEstimationInput { Scores = scores };

            // Native PSN grades follow Xbox rank exactly for the first 20 achievements.
            for (var i = 0; i < 20; i++)
            {
                input.OtherPlatformValues[scores[i].ApiName] = (i + 1) * 5;
                input.NativeGrades[scores[i].ApiName] = i >= 17 ? TrophyGrade.Gold : i >= 10 ? TrophyGrade.Silver : TrophyGrade.Bronze;
            }

            // The ten missing ones also exist on Xbox with high values, so should map high.
            for (var i = 20; i < 30; i++) input.OtherPlatformValues[scores[i].ApiName] = (i + 1) * 5;

            var estimates = TrophyGradeEstimator.Estimate(input);
            Assert.AreEqual(10, estimates.Count);
            Assert.IsTrue(estimates.Count(e => e.Grade >= TrophyGrade.Silver) >= 8);
        }

        // ------------------------------------------------------------------ gamerscore

        [TestMethod]
        public void Gamerscore_BaseBlockSumsToExactly1000WithValidValues()
        {
            var estimates = GamerscoreEstimator.Estimate(new GamerscoreEstimationInput { Scores = Spread(100) });
            Assert.AreEqual(100, estimates.Count);
            Assert.AreEqual(1000, estimates.Sum(e => e.Value));
            Assert.IsTrue(estimates.All(e => e.Value % 5 == 0 && e.Value >= 5 && e.Value <= 200));
        }

        [TestMethod]
        public void Gamerscore_ValuesClusterNearAverageWithCapstoneSpike()
        {
            var estimates = GamerscoreEstimator.Estimate(new GamerscoreEstimationInput { Scores = Spread(100) });
            var capstone = estimates.Single(e => e.ApiName == "ach99").Value;
            var median = estimates.Select(e => e.Value).OrderBy(v => v).ElementAt(50);

            Assert.IsTrue(median >= 5 && median <= 20, "median was " + median);
            Assert.IsTrue(capstone >= 3 * 10, "capstone was " + capstone);
        }

        [TestMethod]
        public void Gamerscore_SmallListStillGetsTheFullBlock()
        {
            var estimates = GamerscoreEstimator.Estimate(new GamerscoreEstimationInput { Scores = Spread(12) });
            Assert.AreEqual(1000, estimates.Sum(e => e.Value));
            Assert.IsTrue(estimates.All(e => e.Value <= 200));
        }

        [TestMethod]
        public void Gamerscore_HugeListSplitsIntoBlocksOf100WorthOneThousandEach()
        {
            // Halo MCC scale.
            var estimates = GamerscoreEstimator.Estimate(new GamerscoreEstimationInput { Scores = Spread(700) });
            Assert.AreEqual(700, estimates.Count);

            var blocks = estimates.GroupBy(e => e.Block).ToList();
            Assert.AreEqual(7, blocks.Count);
            foreach (var block in blocks)
            {
                Assert.AreEqual(100, block.Count());
                Assert.AreEqual(1000, block.Sum(e => e.Value));
            }
        }

        [TestMethod]
        public void Gamerscore_UniformSetSplitsEvenlyAndLeftoversGoToMilestones()
        {
            var scores = Enumerable.Range(0, 90).Select(i => Score("hid" + i, difficulty: 1, capstone: i == 89)).ToList();
            var estimates = GamerscoreEstimator.Estimate(new GamerscoreEstimationInput
            {
                Scores = scores,
                Game = new GameScoring { IsUniformSet = true }
            });

            Assert.AreEqual(1000, estimates.Sum(e => e.Value));
            var common = estimates.GroupBy(e => e.Value).OrderByDescending(g => g.Count()).First();
            Assert.IsTrue(common.Count() >= 80, "uniform set should be almost entirely one value");
            Assert.IsTrue(estimates.Single(e => e.ApiName == "hid89").Value >= common.Key);
        }

        [TestMethod]
        public void Gamerscore_LadderIsFlatWithABumpAtTheCapstone()
        {
            var scores = new List<AchievementScore>();
            for (var i = 0; i < 20; i++) scores.Add(Score("filler" + i, difficulty: 2));
            var ladder = new[] { 1, 2, 3, 4, 5 };
            foreach (var step in ladder)
            {
                scores.Add(Score("win" + step, difficulty: step, series: "wins", position: step));
            }

            var estimates = GamerscoreEstimator.Estimate(new GamerscoreEstimationInput { Scores = scores })
                .ToDictionary(e => e.ApiName, e => e.Value);

            // Flat: the first four steps sit within one step (5 G) of each other.
            var flat = new[] { estimates["win1"], estimates["win2"], estimates["win3"], estimates["win4"] };
            Assert.IsTrue(flat.Max() - flat.Min() <= 5, string.Join(",", flat));
            Assert.IsTrue(estimates["win5"] > flat.Max());
        }

        [TestMethod]
        public void Gamerscore_FillInsAreAnExtraBlockPricedFromNativeValues()
        {
            var scores = Spread(60);
            var input = new GamerscoreEstimationInput { Scores = scores };
            for (var i = 0; i < 40; i++) input.NativeValues[scores[i].ApiName] = 20;

            var estimates = GamerscoreEstimator.Estimate(input);
            Assert.AreEqual(20, estimates.Count);
            Assert.AreEqual(400, estimates.Sum(e => e.Value)); // 20 achievements at the native average of 20 G
        }

        [TestMethod]
        public void Gamerscore_AllocatorHandlesExtremeWeightsWithoutBreakingRules()
        {
            var weights = new List<double> { 1000, 1, 1, 1, 1, 1 };
            var values = GamerscoreEstimator.AllocateBlock(weights, null, 1000, false, new EstimationSettings());
            Assert.AreEqual(1000, values.Sum());
            Assert.IsTrue(values.All(v => v >= 5 && v <= 200 && v % 5 == 0));
        }

        // ------------------------------------------------------------------ privacy

        [TestMethod]
        public void Privacy_RequestHasNoKeysOutsideTheAllowlist()
        {
            var context = new EstimationGameContext
            {
                Title = "A Short Hike", ReleaseYear = 2019, Genre = "Adventure", TargetPlatform = "psn",
                Achievements = new List<PublicAchievement>
                {
                    new PublicAchievement { ApiName = "ACH_1", DisplayName = "First flight", Description = "Fly for the first time", RarityPercent = 72.34 }
                }
            };

            var requests = EstimationRequestBuilder.Build(context);
            Assert.AreEqual(1, requests.Count);
            Assert.AreEqual(0, PrivacyFilter.UnexpectedKeys(requests[0].Json).Count);

            // The real api name never leaves the machine: only an opaque id does.
            Assert.IsFalse(requests[0].Json.Contains("ACH_1"));
            Assert.AreEqual("ACH_1", requests[0].IdMap["a0001"]);
        }

        [TestMethod]
        public void Privacy_RedactsCredentialsAndPersonalDetailsInText()
        {
            Assert.IsTrue(PrivacyFilter.LooksSensitive("contact me at someone@example.com"));
            Assert.IsTrue(PrivacyFilter.LooksSensitive("Bearer abc123def456"));
            Assert.IsTrue(PrivacyFilter.LooksSensitive(@"saved in C:\Users\Lily\Documents"));
            Assert.IsTrue(PrivacyFilter.LooksSensitive("npsso: abcdef"));
            Assert.IsTrue(PrivacyFilter.LooksSensitive("key AIzaSyD0123456789abcdefghijklmnopqrstuv0"));
            Assert.IsFalse(PrivacyFilter.LooksSensitive("Defeat the final boss without taking damage"));
        }

        [TestMethod]
        public void Privacy_BlocksARequestWithUnexpectedFields()
        {
            var json = "{\"task\":\"x\",\"unlockTime\":\"2025-01-01\"}";
            Assert.ThrowsException<InvalidOperationException>(() => PrivacyFilter.AssertSafe(json));
        }

        [TestMethod]
        public void Request_LargeListsAreChunkedWithStableIds()
        {
            var context = new EstimationGameContext
            {
                Title = "Geometry Dash", TargetPlatform = "xbox",
                Achievements = Enumerable.Range(0, 250)
                    .Select(i => new PublicAchievement { ApiName = "g" + i, DisplayName = "Level " + i, Description = "Beat level " + i })
                    .ToList()
            };

            var requests = EstimationRequestBuilder.Build(context, 100);
            Assert.AreEqual(3, requests.Count);
            Assert.AreEqual(100, requests[0].IdMap.Count);
            Assert.AreEqual(50, requests[2].IdMap.Count);
            Assert.AreEqual("g100", requests[1].IdMap["a0101"]);
        }

        [TestMethod]
        public void Calibration_SummarisesNativeListsBySize()
        {
            var lists = new[]
            {
                new NativeTrophyList { Grades = Enumerable.Repeat(TrophyGrade.Gold, 11).Concat(new[] { TrophyGrade.Silver }).ToList() },
                new NativeTrophyList { Grades = Enumerable.Repeat(TrophyGrade.Bronze, 50).ToList() }
            };

            var profile = CalibrationProfile.Build(lists);
            Assert.AreEqual(2, profile.Rows.Count);
            Assert.AreEqual(1020, profile.Rows[0].AveragePoints);
            Assert.AreEqual(1.0, profile.Rows[1].BronzeShare);
        }
    }
}
