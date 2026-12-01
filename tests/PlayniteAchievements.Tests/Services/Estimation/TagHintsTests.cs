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
        public void OnlyBuiltInTagsAreKeptAndNamedReadably()
        {
            var names = TagHints.DisplayNames(new[] { "winCondition", "u-1a2b3c4d", "Softcore", "PostGame", "SideQuest" });

            Assert.AreEqual("Side Quest, Win Condition, Post Game", string.Join(", ", names));
        }
    }
}
