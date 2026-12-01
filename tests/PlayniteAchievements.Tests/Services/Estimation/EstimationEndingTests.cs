using Microsoft.VisualStudio.TestTools.UnitTesting;
using PlayniteAchievements.Services.Estimation;
using System;
using System.Collections.Generic;
using System.Linq;

namespace PlayniteAchievements.Services.Estimation.Tests
{
    [TestClass]
    public class EstimationEndingTests
    {
        private static AchievementScore Ach(string id, int difficulty = 3, EndingRole role = EndingRole.None,
            AchievementKind kind = AchievementKind.StoryMilestone, bool capstone = false)
        {
            return new AchievementScore
            {
                ApiName = id, Difficulty = difficulty, Kind = kind, Phase = GamePhase.Mid,
                IsCapstone = capstone, EndingRole = role, Confidence = 1.0
            };
        }

        private static List<AchievementScore> Filler(int count)
        {
            return Enumerable.Range(0, count).Select(i => Ach("f" + i, difficulty: 2 + i % 3)).ToList();
        }

        private static Dictionary<string, int> Values(List<AchievementScore> scores) =>
            GamerscoreEstimator.Estimate(new GamerscoreEstimationInput { Scores = scores })
                .ToDictionary(e => e.ApiName, e => e.Value, StringComparer.OrdinalIgnoreCase);

        [TestMethod]
        public void TrueEndingIsWorthMoreThanTheOtherEndings()
        {
            var scores = Filler(37);
            scores.Add(Ach("trueEnd", 3, EndingRole.True, AchievementKind.TrueEnding, capstone: true));
            scores.Add(Ach("endA", 3, EndingRole.Standard, capstone: true));
            scores.Add(Ach("endB", 3, EndingRole.Standard, capstone: true));

            var v = Values(scores);

            Assert.IsTrue(v["trueEnd"] > v["endA"], "true " + v["trueEnd"] + " vs " + v["endA"]);
            Assert.AreEqual(v["endA"], v["endB"], "equal standard endings stay equal");
        }

        [TestMethod]
        public void AnAlternateRouteSitsBetweenTheTrueAndTheOrdinaryEndings()
        {
            var scores = Filler(36);
            scores.Add(Ach("trueEnd", 3, EndingRole.True, AchievementKind.TrueEnding, capstone: true));
            scores.Add(Ach("alt", 3, EndingRole.Alternate, capstone: true));
            scores.Add(Ach("std", 3, EndingRole.Standard, capstone: true));
            scores.Add(Ach("std2", 3, EndingRole.Standard, capstone: true));

            var v = Values(scores);

            Assert.IsTrue(v["trueEnd"] >= v["alt"], "true " + v["trueEnd"] + " alt " + v["alt"]);
            Assert.IsTrue(v["alt"] > v["std"], "alt " + v["alt"] + " std " + v["std"]);
        }

        [TestMethod]
        public void ADemandingEndingOutranksAnEasyOneOfTheSameRole()
        {
            var scores = Filler(37);
            scores.Add(Ach("easy", 2, EndingRole.Standard));
            scores.Add(Ach("hard", 5, EndingRole.Standard));
            scores.Add(Ach("other", 3, EndingRole.Standard));

            var v = Values(scores);

            Assert.IsTrue(v["hard"] > v["easy"], "hard " + v["hard"] + " easy " + v["easy"]);
        }

        [TestMethod]
        public void EndingsThatAreEqualStayFlat()
        {
            var scores = Filler(37);
            for (var i = 0; i < 3; i++) scores.Add(Ach("end" + i, 3, EndingRole.Standard));

            var v = Values(scores);

            Assert.AreEqual(v["end0"], v["end1"]);
            Assert.AreEqual(v["end1"], v["end2"]);
        }

        [TestMethod]
        public void AGameWithOneEndingKeepsTheCapstoneValue()
        {
            var withRole = Filler(39);
            withRole.Add(Ach("end", 3, EndingRole.True, AchievementKind.TrueEnding, capstone: true));
            var withoutRole = Filler(39);
            withoutRole.Add(Ach("end", 3, EndingRole.None, AchievementKind.TrueEnding, capstone: true));

            Assert.AreEqual(Values(withoutRole)["end"], Values(withRole)["end"]);
        }

        [TestMethod]
        public void AnEndingIsAboutTwiceTheListAverageNotAFewTimesIt()
        {
            // Real Win Condition achievements sit at a median of about 1.9 times their list's average (p90 about 3.6).
            foreach (var count in new[] { 30, 50, 80 })
            {
                var scores = Filler(count - 1);
                scores.Add(Ach("end", 3, EndingRole.True, AchievementKind.TrueEnding, capstone: true));
                var v = Values(scores);
                var rel = v["end"] / v.Values.Average();

                Assert.IsTrue(rel >= 1.5 && rel <= 3.0, count + " achievements: ending was " + rel.ToString("0.00") + " times the average");
            }
        }

        [TestMethod]
        public void EveryEndingIsAGoldReasonSoRealEqualEndingsCanAllBeGold()
        {
            var scores = new List<AchievementScore>
            {
                Ach("a", 2, EndingRole.Standard), Ach("b", 2, EndingRole.Alternate), Ach("c", 2, EndingRole.True, AchievementKind.TrueEnding), Ach("d", 2)
            };

            var reasons = TrophyGradeEstimator.GoldReasons(scores);

            Assert.IsTrue(reasons.ContainsKey("a") && reasons.ContainsKey("b") && reasons.ContainsKey("c"));
            Assert.IsFalse(reasons.ContainsKey("d"));
        }

        [TestMethod]
        public void ResultsAreDeterministicAndBlockStillSumsTo1000()
        {
            var scores = Filler(37);
            scores.Add(Ach("t", 3, EndingRole.True, AchievementKind.TrueEnding, capstone: true));
            scores.Add(Ach("a", 4, EndingRole.Alternate));
            scores.Add(Ach("s", 3, EndingRole.Standard));

            var first = Values(scores);
            var second = Values(scores);

            Assert.AreEqual(1000, first.Values.Sum());
            Assert.IsTrue(first.All(p => second[p.Key] == p.Value));
            Assert.IsTrue(first.Values.All(x => x % 5 == 0 && x >= 5 && x <= 200));
        }
    }

    [TestClass]
    public class EstimationEndingParserTests
    {
        [TestMethod]
        public void AnOlderResponseThatTaggedATrueEndingIsReadAsTheTrueEnding()
        {
            var scores = new List<AchievementScore> { new AchievementScore { ApiName = "a", Kind = AchievementKind.TrueEnding } };

            EstimationResponseParser.ReconcileEndings(scores);

            Assert.AreEqual(EndingRole.True, scores[0].EndingRole);
        }

        [TestMethod]
        public void AnOrdinaryEndingNoLongerClaimsToBeTheTrueEnding()
        {
            var scores = new List<AchievementScore>
            {
                new AchievementScore { ApiName = "a", Kind = AchievementKind.TrueEnding, EndingRole = EndingRole.Standard },
                new AchievementScore { ApiName = "b", Kind = AchievementKind.StoryMilestone, EndingRole = EndingRole.True }
            };

            EstimationResponseParser.ReconcileEndings(scores);

            Assert.AreEqual(AchievementKind.StoryMilestone, scores[0].Kind);
            Assert.AreEqual(AchievementKind.TrueEnding, scores[1].Kind);
        }

        [TestMethod]
        public void EndingRolesParse()
        {
            Assert.AreEqual(EndingRole.True, EstimationResponseParser.ParseEndingRole("true"));
            Assert.AreEqual(EndingRole.Alternate, EstimationResponseParser.ParseEndingRole(" Alternate "));
            Assert.AreEqual(EndingRole.Standard, EstimationResponseParser.ParseEndingRole("standard"));
            Assert.AreEqual(EndingRole.None, EstimationResponseParser.ParseEndingRole("none"));
            Assert.AreEqual(EndingRole.None, EstimationResponseParser.ParseEndingRole(null));
        }
    }
}
