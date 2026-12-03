using Microsoft.VisualStudio.TestTools.UnitTesting;
using PlayniteAchievements.Services.Estimation;
using System;
using System.Collections.Generic;
using System.Linq;

namespace PlayniteAchievements.Services.Estimation.Tests
{
    /// <summary>
    /// Games whose native list covers only part of their achievements (Cuphead's Xbox values cover 24 of 28; Hollow Knight's
    /// PlayStation trophies cover fewer than Steam has). What the platform has stays as it is; the rest are fill-ins.
    /// </summary>
    [TestClass]
    public class EstimationPartialNativeTests
    {
        private static EstimationSourceGame Game(bool pointsAreGamerscore, bool fromXboxMetadata, int total, int withValue)
        {
            var game = new EstimationSourceGame
            {
                PlayniteGameId = Guid.NewGuid(), Title = "Partial", PointsAreGamerscore = pointsAreGamerscore, PointsFromXboxMetadata = fromXboxMetadata
            };
            for (var i = 0; i < total; i++)
            {
                game.Achievements.Add(new EstimationSourceAchievement
                {
                    ApiName = "a" + i, DisplayName = "Ach " + i,
                    NativePoints = i < withValue ? (int?)(i < 4 ? 60 : 35) : null
                });
            }

            return game;
        }

        [TestMethod]
        public void ASteamGameWithXboxValuesForMostAchievementsGetsFillInsForTheRest()
        {
            var plan = EstimationPlanner.Plan(Game(pointsAreGamerscore: false, fromXboxMetadata: true, total: 28, withValue: 24), new EstimationRunOptions());

            Assert.AreEqual(4, plan.PointsTargets.Count, "only the four Xbox does not have");
            Assert.AreEqual(24, plan.NativeGamerscore.Count, "the Xbox values stay as they are and anchor the rest");
            Assert.IsFalse(plan.Notes.Any(n => n.Contains("not Xbox Gamerscore")));
        }

        [TestMethod]
        public void PointsFromAnotherFamilyStillBlockGamerscore()
        {
            var plan = EstimationPlanner.Plan(Game(pointsAreGamerscore: false, fromXboxMetadata: false, total: 28, withValue: 24), new EstimationRunOptions());

            Assert.AreEqual(0, plan.PointsTargets.Count);
            Assert.IsTrue(plan.Notes.Any(n => n.Contains("not Xbox Gamerscore")));
        }

        private static List<AchievementScore> Scores(int count) =>
            Enumerable.Range(0, count).Select(i => new AchievementScore
            {
                ApiName = "a" + i, Difficulty = 2 + i % 2, Kind = AchievementKind.StoryMilestone, Phase = GamePhase.Mid, Confidence = 1
            }).ToList();

        private static List<GamerscoreEstimate> FillIns(int natives, Func<int, int> nativeValue, int fillIns = 8)
        {
            var map = Enumerable.Range(0, natives).ToDictionary(i => "a" + i, nativeValue, StringComparer.OrdinalIgnoreCase);
            return GamerscoreEstimator.Estimate(new GamerscoreEstimationInput { Scores = Scores(natives + fillIns), NativeValues = map });
        }

        [TestMethod]
        public void AGameWhoseNativesAreAllTwoGamerscoreGetsFillInsNearTwoNotFive()
        {
            var result = FillIns(31, i => 2);

            Assert.AreEqual(8, result.Count);
            Assert.IsTrue(result.All(e => e.Value >= 1 && e.Value <= 4), string.Join(",", result.Select(e => e.Value)));
        }

        [TestMethod]
        public void NativesThatUseOddValuesAlongsideTheUsualOnesAllowOddFillIns()
        {
            var odd = new[] { 21, 28, 32, 16, 64, 18, 21, 28 };
            var result = FillIns(24, i => i % 3 == 0 ? odd[(i / 3) % odd.Length] : 10);

            Assert.AreEqual(8, result.Count);
            Assert.IsTrue(result.Any(e => e.Value % 5 != 0), "an odd value is allowed: " + string.Join(",", result.Select(e => e.Value)));
            Assert.IsTrue(result.All(e => e.Value >= 1 && e.Value <= 200));
        }

        [TestMethod]
        public void AStrayOddNativeValueChangesNothing()
        {
            var result = FillIns(24, i => i == 0 ? 7 : 10);

            Assert.IsTrue(result.All(e => e.Value % 5 == 0 && e.Value >= 5), string.Join(",", result.Select(e => e.Value)));
        }

        [TestMethod]
        public void NativesInTheUsualMultiplesOfFiveKeepTheUsualRules()
        {
            var result = FillIns(24, i => i % 2 == 0 ? 10 : 20);

            Assert.IsTrue(result.All(e => e.Value % 5 == 0 && e.Value >= 5));
        }

        [TestMethod]
        public void FillInsNextToNativeGamerscoreAreAnExtraBlockPricedFromTheNativeAverage()
        {
            var scores = Enumerable.Range(0, 28).Select(i => new AchievementScore
            {
                ApiName = "a" + i, Difficulty = 2 + i % 3, Kind = AchievementKind.StoryMilestone, Phase = GamePhase.Mid, Confidence = 1
            }).ToList();
            var natives = Enumerable.Range(0, 24).ToDictionary(i => "a" + i, i => i < 4 ? 60 : 35, StringComparer.OrdinalIgnoreCase);
            var nativeTotal = natives.Values.Sum();

            var result = GamerscoreEstimator.Estimate(new GamerscoreEstimationInput { Scores = scores, NativeValues = natives });

            Assert.AreEqual(4, result.Count, "only the achievements without a native value");
            Assert.IsTrue(result.All(e => !natives.ContainsKey(e.ApiName)));
            Assert.IsTrue(result.All(e => e.Value % 5 == 0 && e.Value >= 5 && e.Value <= 200));
            var avg = nativeTotal / 24.0;
            var extra = result.Sum(e => e.Value);
            Assert.IsTrue(extra >= avg * 4 * 0.7 && extra <= avg * 4 * 1.3, "extra block " + extra + " vs native average " + avg.ToString("0.0") + " x 4");
        }
    }
}
