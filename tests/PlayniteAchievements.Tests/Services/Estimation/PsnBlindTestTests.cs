using Microsoft.VisualStudio.TestTools.UnitTesting;
using PlayniteAchievements.Services.Estimation;

namespace PlayniteAchievements.Services.Estimation.Tests
{
    // "Psn" in the class name makes the build workflow run these.
    [TestClass]
    public class PsnBlindTestTests
    {
        [TestMethod]
        public void Hide_RemovesRealValuesAndPlatinum_WithoutChangingTheOriginal()
        {
            var real = new EstimationSourceGame { PlayniteGameId = System.Guid.NewGuid(), Title = "Game" };
            real.Achievements.Add(new EstimationSourceAchievement { ApiName = "a", NativeTrophyType = "gold", NativePoints = 50 });
            real.Achievements.Add(new EstimationSourceAchievement { ApiName = "p", NativeTrophyType = "platinum" });

            var copy = BlindTest.Hide(real, trophies: true, points: true);

            Assert.AreEqual(1, copy.Achievements.Count);
            Assert.IsNull(copy.Achievements[0].NativeTrophyType);
            Assert.IsNull(copy.Achievements[0].NativePoints);
            Assert.AreNotEqual(real.PlayniteGameId, copy.PlayniteGameId);
            Assert.AreEqual("gold", real.Achievements[0].NativeTrophyType);
            Assert.AreEqual(50, real.Achievements[0].NativePoints);
        }

        [TestMethod]
        public void Scrub_RemovesGradesAndScores_KeepsDifficulty()
        {
            var text = BlindTest.Scrub("Boss (Gold, 50G) worth 30 Gamerscore. Difficulty 8/10, about 20 hours.");

            Assert.IsFalse(text.Contains("Gold"));
            Assert.IsFalse(text.Contains("50G"));
            Assert.IsFalse(text.Contains("30"));
            StringAssert.Contains(text, "Difficulty 8/10, about 20 hours.");
        }
    }
}
