using Microsoft.VisualStudio.TestTools.UnitTesting;
using PlayniteAchievements.Services.Estimation;
using System;
using System.Collections.Generic;
using System.Linq;

namespace PlayniteAchievements.Services.Estimation.Tests
{
    [TestClass]
    public class TagHintsTests
    {
        private static IDictionary<string, IList<string>> Tags(string id, params string[] tags) =>
            new Dictionary<string, IList<string>>(StringComparer.OrdinalIgnoreCase) { [id] = tags.ToList() };

        private static AchievementScore Score(AchievementKind kind = AchievementKind.Unknown, int difficulty = 2, GamePhase phase = GamePhase.Mid) =>
            new AchievementScore { ApiName = "a", Kind = kind, Difficulty = difficulty, Phase = phase };

        [TestMethod]
        public void WinConditionMakesAnUnflaggedAchievementAnEnding()
        {
            var s = Score(AchievementKind.Unknown);

            TagHints.Apply(new[] { s }, Tags("a", "WinCondition"));

            Assert.AreEqual(EndingRole.Standard, s.EndingRole);
            Assert.AreEqual(AchievementKind.StoryMilestone, s.Kind);
        }

        [TestMethod]
        public void WinConditionNeverDowngradesAnEndingTheModelRanked()
        {
            var s = Score(AchievementKind.TrueEnding);
            s.EndingRole = EndingRole.True;

            TagHints.Apply(new[] { s }, Tags("a", "WinCondition"));

            Assert.AreEqual(EndingRole.True, s.EndingRole);
            Assert.AreEqual(AchievementKind.TrueEnding, s.Kind);
        }

        [TestMethod]
        public void PostGameIsLateInTheGame()
        {
            var s = Score(AchievementKind.Boss, phase: GamePhase.Early);

            TagHints.Apply(new[] { s }, Tags("a", "PostGame"));

            Assert.AreEqual(GamePhase.Late, s.Phase);
            Assert.AreEqual(AchievementKind.Boss, s.Kind);
        }

        [TestMethod]
        public void ATagOnlyDecidesTheKindWhenTheModelHadNoOpinion()
        {
            var unknown = Score(AchievementKind.Unknown);
            var boss = Score(AchievementKind.Boss);

            TagHints.Apply(new[] { unknown }, Tags("a", "Collectable"));
            TagHints.Apply(new[] { boss }, Tags("a", "Collectable"));

            Assert.AreEqual(AchievementKind.Collectible, unknown.Kind);
            Assert.AreEqual(AchievementKind.Boss, boss.Kind);
        }

        [TestMethod]
        public void CumulativeIsAGrindAndChallengeIsNeverTrivial()
        {
            var grind = Score(AchievementKind.Optional);
            var challenge = Score(AchievementKind.Boss, difficulty: 1);

            TagHints.Apply(new[] { grind }, Tags("a", "Cumulative"));
            TagHints.Apply(new[] { challenge }, Tags("a", "Challenge"));

            Assert.AreEqual(AchievementKind.Grind, grind.Kind);
            Assert.AreEqual(3, challenge.Difficulty);
        }

        [TestMethod]
        public void UntaggedAchievementsAreLeftAlone()
        {
            var s = Score(AchievementKind.Unknown);

            var changed = TagHints.Apply(new[] { s }, new Dictionary<string, IList<string>>());

            Assert.AreEqual(0, changed);
            Assert.AreEqual(EndingRole.None, s.EndingRole);
        }

        [TestMethod]
        public void AchievementsExportHasTitleDescriptionTagsAndTheValue()
        {
            var record = new NativeListRecord
            {
                GameId = Guid.NewGuid(), Title = "Some Game", Platform = NativePlatform.PlayStation, Origin = "Native",
                Rows = new List<NativeSourceRow>
                {
                    new NativeSourceRow { ApiName = "1", TrophyType = "gold", Name = "The End", Description = "Finish, the story", Hidden = true, Tags = new List<string> { "Win Condition", "Post Game" } },
                    new NativeSourceRow { ApiName = "2", TrophyType = "platinum", Name = "Platinum", Description = "All" },
                    new NativeSourceRow { ApiName = "3", TrophyType = "bronze", Name = "First Steps", Description = "Start" }
                }
            };

            var csv = NativeStatisticsExport.BuildAchievementsCsv(new[] { record });
            var lines = csv.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);

            var twin = new NativeListRecord { GameId = Guid.NewGuid(), Title = "Some Game", Platform = record.Platform, Origin = record.Origin, Rows = record.Rows };
            csv = NativeStatisticsExport.BuildAchievementsCsv(new[] { record, twin });
            lines = csv.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);

            Assert.AreEqual(3, lines.Length, "header plus two rows; the platinum is left out and a repeated list counts once");
            Assert.IsTrue(lines[1].Contains("The End,\"Finish, the story\",yes,Win Condition; Post Game,gold"), lines[1]);
            Assert.IsTrue(lines[2].Contains("First Steps,Start,no,,bronze"), lines[2]);
        }

        [TestMethod]
        public void TrueAchievementsFlagsTheBuiltInTagsDoNotCoverStillCount()
        {
            var timeConsuming = Score(AchievementKind.Unknown, difficulty: 1);
            var secondRun = Score(AchievementKind.Boss, phase: GamePhase.Early);
            var cumulative = Score(AchievementKind.Optional);

            TagHints.Apply(new[] { timeConsuming }, Tags("a", "TimeConsuming"));
            TagHints.Apply(new[] { secondRun }, Tags("a", "MultiplePlaythroughsRequired"));
            TagHints.Apply(new[] { cumulative }, Tags("a", "CumulativePlus"));

            Assert.AreEqual(AchievementKind.Grind, timeConsuming.Kind);
            Assert.AreEqual(3, timeConsuming.Difficulty);
            Assert.AreEqual(GamePhase.Late, secondRun.Phase);
            Assert.AreEqual(AchievementKind.Grind, cumulative.Kind);
            Assert.AreEqual("Time Consuming, Multiple Playthroughs Required", string.Join(", ", TagHints.DisplayNames(new[] { "MultiplePlaythroughsRequired", "TimeConsuming", "u-abc" }).OrderByDescending(x => x.StartsWith("Time"))));
        }

        [TestMethod]
        public void ASavedPlatformListBorrowsTagsFromTheGamesOwnAchievementsByName()
        {
            var own = new List<EstimationSourceAchievement>
            {
                new EstimationSourceAchievement { ApiName = "x1", DisplayName = "Embrace the Void!", Tags = new List<string> { "WinCondition", "Difficulty" } },
                new EstimationSourceAchievement { ApiName = "x2", DisplayName = "Twin", Tags = new List<string> { "Collectable" } },
                new EstimationSourceAchievement { ApiName = "x3", DisplayName = "Twin", Tags = new List<string> { "Missable" } },
                new EstimationSourceAchievement { ApiName = "x4", DisplayName = "No Tags Here" }
            };
            var rows = new List<NativeSourceRow>
            {
                new NativeSourceRow { Name = "embrace the void" },
                new NativeSourceRow { Name = "Twin" },
                new NativeSourceRow { Name = "No Tags Here" },
                new NativeSourceRow { Name = "Already", Tags = new List<string> { "Missable" } }
            };

            NativeListCollector.FillTagsByName(rows, NativeListCollector.TagsByName(own));

            Assert.AreEqual("Difficulty, Win Condition", string.Join(", ", rows[0].Tags.OrderBy(x => x)));
            Assert.AreEqual(0, rows[1].Tags.Count, "two achievements share the name with different tags, so it is skipped");
            Assert.AreEqual(0, rows[2].Tags.Count);
            Assert.AreEqual("Missable", string.Join(", ", rows[3].Tags));
        }

        [TestMethod]
        public void TagsRealListsRewardRaiseTheValueScoreAndTheGamerscoreWeight()
        {
            var plain = Score(AchievementKind.StoryMilestone, difficulty: 3);
            var timeConsuming = Score(AchievementKind.StoryMilestone, difficulty: 3);
            var both = Score(AchievementKind.StoryMilestone, difficulty: 3);

            TagHints.Apply(new[] { timeConsuming }, Tags("a", "TimeConsuming"));
            TagHints.Apply(new[] { both }, Tags("a", "Difficulty", "TimeConsuming"));

            Assert.IsTrue(ValueScoring.Raw(timeConsuming) > ValueScoring.Raw(plain));
            Assert.AreEqual(1.0, plain.TagWeightFactor);
            Assert.AreEqual(1.5, timeConsuming.TagWeightFactor);
            Assert.AreEqual(1.5, both.TagWeightFactor, "the strongest tag counts; they do not add up");
        }

        [TestMethod]
        public void AGamerscoreWithATimeConsumingTagIsHigherThanTheSameAchievementWithout()
        {
            var scores = new List<AchievementScore>();
            for (var i = 0; i < 38; i++) scores.Add(new AchievementScore { ApiName = "f" + i, Difficulty = 3, Kind = AchievementKind.StoryMilestone, Phase = GamePhase.Mid, Confidence = 1 });
            var tagged = new AchievementScore { ApiName = "t", Difficulty = 3, Kind = AchievementKind.StoryMilestone, Phase = GamePhase.Mid, Confidence = 1 };
            var untagged = new AchievementScore { ApiName = "u", Difficulty = 3, Kind = AchievementKind.StoryMilestone, Phase = GamePhase.Mid, Confidence = 1 };
            scores.Add(tagged);
            scores.Add(untagged);
            TagHints.Apply(new[] { tagged }, Tags("t", "TimeConsuming"));

            var v = GamerscoreEstimator.Estimate(new GamerscoreEstimationInput { Scores = scores }).ToDictionary(e => e.ApiName, e => e.Value);

            Assert.IsTrue(v["t"] > v["u"], "tagged " + v["t"] + " untagged " + v["u"]);
            Assert.AreEqual(1000, v.Values.Sum());
        }

        [TestMethod]
        public void OnlyBuiltInTagsAreKeptAndNamedReadably()
        {
            var names = TagHints.DisplayNames(new[] { "winCondition", "u-1a2b3c4d", "Softcore", "PostGame", "SideQuest" });

            Assert.AreEqual("Side Quest, Win Condition, Post Game", string.Join(", ", names));
        }
    }
}
