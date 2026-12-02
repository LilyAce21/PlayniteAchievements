using Microsoft.VisualStudio.TestTools.UnitTesting;
using PlayniteAchievements.Services.Estimation;
using System;

namespace PlayniteAchievements.Services.Estimation.Tests
{
    [TestClass]
    public class AchievementTextTests
    {
        [TestMethod]
        public void AJsonNameGivesItsEnglishText()
        {
            var raw = "{\n  \"english\": \"Antegria Token\",\n  \"token\": \"NEW_ACHIEVEMENT_2_0_NAME\"\n}";

            Assert.AreEqual("Antegria Token", AchievementText.Clean(raw));
        }

        [TestMethod]
        public void WithoutEnglishTheFirstReadableValueIsUsedNotTheIdentifier()
        {
            var raw = "{\"token\":\"NEW_ACHIEVEMENT_2_0_NAME\",\"german\":\"Antegria-Marke\"}";

            Assert.AreEqual("Antegria-Marke", AchievementText.Clean(raw));
        }

        [TestMethod]
        public void OrdinaryAndBrokenTextIsLeftAlone()
        {
            Assert.AreEqual("Too Honest", AchievementText.Clean("Too Honest"));
            Assert.AreEqual("{ not json", AchievementText.Clean("{ not json"));
            Assert.AreEqual("{\"token\":\"NEW_ACHIEVEMENT_2_0_NAME\"}", AchievementText.Clean("{\"token\":\"NEW_ACHIEVEMENT_2_0_NAME\"}"));
            Assert.AreEqual(null, AchievementText.Clean(null));
        }

        [TestMethod]
        public void PlaceholdersAndRawDataAreNotWorthASearch()
        {
            Assert.IsFalse(AchievementText.IsSearchable("NEW_ACHIEVEMENT_2_0_NAME"));
            Assert.IsFalse(AchievementText.IsSearchable("{\"english\":\"x\"}"));
            Assert.IsFalse(AchievementText.IsSearchable("  "));
            Assert.IsTrue(AchievementText.IsSearchable("Too Honest"));
            Assert.IsTrue(AchievementText.IsSearchable("ACE"), "a short capitalised word is a real name");
            Assert.IsTrue(AchievementText.IsSearchable("Papers, Please"));
        }

        [TestMethod]
        public void ADailyQuotaBlockHoldsUntilItEnds()
        {
            var now = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
            GeminiQuotaGate.Block("model-x", now.AddHours(16));

            Assert.AreEqual(now.AddHours(16), GeminiQuotaGate.CheckBlocked("model-x", now.AddHours(1)));
            Assert.IsNull(GeminiQuotaGate.CheckBlocked("other-model", now));
            Assert.IsNull(GeminiQuotaGate.CheckBlocked("model-x", now.AddHours(17)), "the block ends on its own");
            Assert.IsNull(GeminiQuotaGate.CheckBlocked("model-x", now.AddHours(1)), "and stays gone once it has ended");
        }
    }
}
