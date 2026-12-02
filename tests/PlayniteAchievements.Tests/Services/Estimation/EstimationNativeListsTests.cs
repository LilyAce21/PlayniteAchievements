using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PlayniteAchievements.Services.Estimation;

namespace PlayniteAchievements.Tests.Services.Estimation
{
    [TestClass]
    public class EstimationNativeListsTests
    {
        private static NativeSourceList Psn(Guid game, string[] grades, bool platinum = true, string pack = null, int packCount = 0, string list = null)
        {
            var rows = grades.Select((g, i) => new NativeSourceRow { ApiName = "t" + i, TrophyType = g }).ToList();
            for (var i = 0; i < packCount; i++)
            {
                rows.Add(new NativeSourceRow { ApiName = "p" + pack + i, TrophyType = "silver", Category = pack, CategoryKind = "DLC" });
            }

            if (platinum) rows.Add(new NativeSourceRow { ApiName = "plat", TrophyType = "platinum" });
            return new NativeSourceList { GameId = game, SourceKey = "PlayStation", ListName = list, Rows = rows };
        }

        private static string[] Grades(int bronze, int silver, int gold) =>
            Enumerable.Repeat("bronze", bronze).Concat(Enumerable.Repeat("silver", silver)).Concat(Enumerable.Repeat("gold", gold)).ToArray();

        private static EstimationSourceGame Steam(Guid id, string title) =>
            new EstimationSourceGame { PlayniteGameId = id, Title = title, ProviderKey = "Steam", Achievements = new List<EstimationSourceAchievement>() };

        [TestMethod]
        public void SavedSourceLists_CountEvenWhenTheGameItselfHasNoGrades()
        {
            var id = Guid.NewGuid();
            var profile = CalibrationProfile.FromSources(new[] { Steam(id, "Steam game") }, new[] { Psn(id, Grades(30, 8, 4)) });

            Assert.AreEqual(1, profile.Lists.Count);
            Assert.AreEqual(42, profile.Lists[0].Size);
            Assert.AreEqual(30 * 15 + 8 * 30 + 4 * 90, profile.Lists[0].Points);
        }

        [TestMethod]
        public void SavedSourceLists_IncompleteOnesAreSkippedAndANativeProviderListWins()
        {
            var id = Guid.NewGuid();
            var own = new EstimationSourceGame
            {
                PlayniteGameId = id, Title = "Own", ProviderKey = "PSN",
                Achievements = Grades(30, 8, 4).Select((g, i) => new EstimationSourceAchievement { ApiName = "o" + i, NativeTrophyType = g })
                    .Concat(new[] { new EstimationSourceAchievement { ApiName = "plat", NativeTrophyType = "platinum" } }).ToList()
            };
            var duplicate = Psn(id, Grades(1, 1, 1));
            var incomplete = Psn(Guid.NewGuid(), Grades(30, 8, 4));
            incomplete.Rows[0].TrophyType = null;

            var profile = CalibrationProfile.FromSources(new[] { own }, new[] { duplicate, incomplete });

            Assert.AreEqual(1, profile.Lists.Count, "the native provider's list is kept and the duplicate and incomplete ones are not");
            Assert.AreEqual(42, profile.Lists[0].Size);
        }

        private static NativeSourceList Xbox(Guid game, int[] points) =>
            new NativeSourceList
            {
                GameId = game, SourceKey = "Xbox",
                Rows = points.Select((p, i) => new NativeSourceRow { ApiName = "x" + i, Name = "Ach " + i, Points = p > 0 ? (int?)p : null }).ToList()
            };

        [TestMethod]
        public void APartialSavedListKeepsItsValuedAchievementsForTheExportButNeverForStatistics()
        {
            var id = Guid.NewGuid();
            var psn = Psn(id, Grades(25, 8, 4));
            psn.Rows[0].TrophyType = null;
            psn.Rows[1].TrophyType = null;
            var xbox = Xbox(Guid.NewGuid(), new[] { 10, 20, 30, 0, 40, 50 });
            var games = new[] { Steam(id, "Some Game") };

            var skippedPlain = new List<NativeListSkip>();
            var plain = NativeListCollector.Collect(games, new[] { psn, xbox }, skippedPlain);
            var withPartial = NativeListCollector.Collect(games, new[] { psn, xbox }, null, includePartial: true);

            Assert.AreEqual(0, plain.Count, "statistics never use a list that is missing values");
            Assert.AreEqual(2, skippedPlain.Count);
            var p = withPartial.Single(r => r.Platform == NativePlatform.PlayStation);
            Assert.IsTrue(p.Partial);
            Assert.AreEqual(2, p.OmittedRows);
            Assert.AreEqual(35, p.Rows.Count(r => !NativeListRecord.IsPlatinum(r.TrophyType)));
            var x = withPartial.Single(r => r.Platform == NativePlatform.Xbox);
            Assert.AreEqual(5, x.Rows.Count);
            Assert.AreEqual(1, x.OmittedRows);
            Assert.AreEqual(0, CalibrationProfile.FromSources(games, new[] { psn, xbox }).Lists.Count);

            var csv = NativeStatisticsExport.BuildCsv(withPartial);
            Assert.IsTrue(csv.Contains("Partial (2 without a value left out)"), "the statistics file lists the partial PlayStation list, marked");
            Assert.IsTrue(csv.Contains("Partial (1 without a value left out)"), "and the partial Xbox list");
            Assert.IsTrue(NativeStatisticsExport.BuildCsv(plain).Contains("ListStatus"));
        }

        [TestMethod]
        public void AListWithNoValueAtAllHasNothingToExport()
        {
            var id = Guid.NewGuid();
            var psn = Psn(id, Grades(25, 8, 4));
            foreach (var row in psn.Rows) row.TrophyType = null;
            var skipped = new List<NativeListSkip>();

            var records = NativeListCollector.Collect(new[] { Steam(id, "Some Game") }, new[] { psn }, skipped, includePartial: true);

            Assert.AreEqual(0, records.Count);
            Assert.AreEqual(1, skipped.Count);
        }

        [TestMethod]
        public void TwoLibraryEntriesWithTheSameNativeListCountOnce()
        {
            var a = Guid.NewGuid();
            var b = Guid.NewGuid();
            var c = Guid.NewGuid();
            var games = new[] { Steam(a, "Slime Rancher"), Steam(b, "Slime Rancher"), Steam(c, "Other Game") };
            var sources = new[] { Psn(a, Grades(14, 10, 6)), Psn(b, Grades(14, 10, 6)), Psn(c, Grades(14, 10, 6)) };

            var profile = CalibrationProfile.FromSources(games, sources);

            Assert.AreEqual(2, profile.BaseListCount, "the repeated game counts once; a different game with the same grades still counts");
        }

        [TestMethod]
        public void NoPlatinumAndUnlabelledPackListsAreLeftOutOfTheBudgetStatistics()
        {
            var tight = Psn(Guid.NewGuid(), Grades(8, 2, 0), platinum: false);            // 300 points: a no-platinum budget
            var withPacks = Psn(Guid.NewGuid(), Grades(0, 40, 40));                       // 4,800 points: packs mixed in, unlabelled
            var normal = Psn(Guid.NewGuid(), Grades(40, 6, 3));

            var profile = CalibrationProfile.FromSources(new List<EstimationSourceGame>(), new[] { tight, withPacks, normal });

            Assert.AreEqual(1, profile.BaseListCount);
            Assert.AreEqual(1, profile.NoPlatinumLists);
            Assert.AreEqual(1, profile.UnlabelledPackLists);
            Assert.AreEqual(1, profile.Lists.Count);
        }

        [TestMethod]
        public void LabelledPacksAreSplitFromTheBaseListAndTheirBudgetsLearned()
        {
            var lists = new List<NativeSourceList>();
            for (var i = 0; i < 6; i++)
            {
                lists.Add(Psn(Guid.NewGuid(), Grades(30, 6, 4), pack: "DLC", packCount: 10));
            }

            var profile = CalibrationProfile.FromSources(new List<EstimationSourceGame>(), lists);

            Assert.AreEqual(6, profile.BaseListCount);
            Assert.IsTrue(profile.Lists.All(l => l.Size == 40), "the base list is the base game alone");
            Assert.AreEqual(6, profile.PackLists.Count);
            Assert.IsTrue(profile.PackLists.All(p => p.Size == 10 && p.Points == 300));
            Assert.AreEqual(300, profile.SuggestedPackBudget);
            Assert.IsNotNull(profile.Extras);
        }

        [TestMethod]
        public void BandIsFittedFromTheLibrarysOwnTotals()
        {
            var lists = new List<NativeSourceList>();
            // ten lists of 1,050 and one of 960: the band is what the library shows, outliers aside
            for (var i = 0; i < 10; i++) lists.Add(Psn(Guid.NewGuid(), Grades(44, 1, 3)));          // 660+30+270 = 960?
            var profile = CalibrationProfile.FromSources(new List<EstimationSourceGame>(), lists);
            Assert.IsNotNull(profile.BandTop);
            Assert.IsNotNull(profile.BandLow);
            Assert.IsTrue(profile.BandLow <= profile.BandTop);
            Assert.AreEqual(0, profile.BandTop % 15);
            Assert.AreEqual(0, profile.BandLow % 15);
        }

        [TestMethod]
        public void XboxSavedListsCountAsGamerscoreLists()
        {
            var id = Guid.NewGuid();
            var xbox = new NativeSourceList
            {
                GameId = id, SourceKey = "Xbox",
                Rows = Enumerable.Range(0, 20).Select(i => new NativeSourceRow { ApiName = "x" + i, Points = 50 }).ToList()
            };
            var profile = CalibrationProfile.FromSources(new[] { Steam(id, "g") }, new[] { xbox });

            Assert.AreEqual(1, profile.GamerscoreRows.Count);
            Assert.AreEqual(1000.0, profile.GamerscoreRows[0].AverageTotal, 0.0001);
        }

        [TestMethod]
        public void TheWholeSavedPlayStationListBeatsSteamRowsGradedFromIt()
        {
            var id = Guid.NewGuid();
            // The Steam game has 12 rows, all graded from PlayStation metadata; the PlayStation list has 20 trophies.
            var steam = new EstimationSourceGame
            {
                PlayniteGameId = id, Title = "Steam game", ProviderKey = "Steam", TrophiesFromPlayStationMetadata = true,
                Achievements = Enumerable.Range(0, 12).Select(i => new EstimationSourceAchievement { ApiName = "s" + i, NativeTrophyType = "bronze", Category = "Steam DLC", CategoryKind = "DLC" }).ToList()
            };

            var records = NativeListCollector.Collect(new[] { steam }, new[] { Psn(id, Grades(14, 4, 2)) });

            Assert.AreEqual(1, records.Count);
            Assert.AreEqual(20, records[0].Rows.Count(r => r.TrophyType != "platinum"), "the full PlayStation list, not the 12 matched rows");
            Assert.IsTrue(records[0].Rows.All(r => r.CategoryKind == null), "and its own categories, not the Steam-side ones");
        }

        [TestMethod]
        public void SteamRowsGradedFromPlayStationStillCountWhenNoWholeListIsSavedYet()
        {
            var steam = new EstimationSourceGame
            {
                PlayniteGameId = Guid.NewGuid(), Title = "Steam game", ProviderKey = "Steam", TrophiesFromPlayStationMetadata = true,
                Achievements = Enumerable.Range(0, 12).Select(i => new EstimationSourceAchievement { ApiName = "s" + i, NativeTrophyType = "bronze" }).ToList()
            };

            Assert.AreEqual(1, NativeListCollector.Collect(new[] { steam }, new List<NativeSourceList>()).Count);
        }

        [TestMethod]
        public void UnusableSavedListsAreReportedWithAPlainReason()
        {
            var noGrades = Psn(Guid.NewGuid(), Grades(30, 8, 4));
            foreach (var row in noGrades.Rows) row.TrophyType = null;                 // saved before grades were recorded
            var partial = Psn(Guid.NewGuid(), Grades(30, 8, 4));
            partial.Rows[0].TrophyType = null;
            partial.Rows[1].TrophyType = null;
            var tiny = Psn(Guid.NewGuid(), Grades(1, 1, 0));
            var xboxNoPoints = new NativeSourceList
            {
                GameId = Guid.NewGuid(), SourceKey = "Xbox",
                Rows = Enumerable.Range(0, 10).Select(i => new NativeSourceRow { ApiName = "x" + i }).ToList()
            };
            var skipped = new List<NativeListSkip>();

            var records = NativeListCollector.Collect(new List<EstimationSourceGame>(), new[] { noGrades, partial, tiny, xboxNoPoints }, skipped);

            Assert.AreEqual(0, records.Count);
            Assert.AreEqual(4, skipped.Count);
            StringAssert.Contains(skipped.Single(k => k.GameId == noGrades.GameId).Reason, "no trophy grades yet");
            StringAssert.Contains(skipped.Single(k => k.GameId == partial.GameId).Reason, "2 of 42 trophies");
            StringAssert.Contains(skipped.Single(k => k.GameId == tiny.GameId).Reason, "Fewer than 3");
            StringAssert.Contains(skipped.Single(k => k.GameId == xboxNoPoints.GameId).Reason, "no Gamerscore yet");
        }

        [TestMethod]
        public void SkippedListsExportWithTheirReason()
        {
            var csv = NativeStatisticsExport.BuildSkippedCsv(new[]
            {
                new NativeListSkip { Title = "Game, The", Platform = NativePlatform.PlayStation, Origin = "Exophase", Rows = 42, Reason = "2 of 40 trophies in the saved list have no grade." }
            });

            StringAssert.Contains(csv, "Game,Platform,Origin,Rows,Reason");
            StringAssert.Contains(csv, "\"Game, The\",PlayStation,Exophase,42,2 of 40 trophies in the saved list have no grade.");
        }

        [TestMethod]
        public void NativeListsAreGroupedByThePlatformsOwnCategoriesNotTheOnesAMetadataSourceSet()
        {
            // A native Xbox list: the platform has no groups, but SteamHunters filed four rows under an update.
            var xbox = new EstimationSourceGame
            {
                PlayniteGameId = Guid.NewGuid(), Title = "A Short Hike", ProviderKey = "Xbox", PointsAreGamerscore = true,
                Achievements = Enumerable.Range(0, 12).Select(i => new EstimationSourceAchievement
                {
                    ApiName = "x" + i, NativePoints = 1000 / 12 + (i == 0 ? 1000 % 12 : 0),
                    PlatformCategoryKnown = true, PlatformCategory = null, PlatformCategoryKind = null,
                    Category = i < 8 ? null : "The Boating Update", CategoryKind = i < 8 ? null : "Update"
                }).ToList()
            };

            var record = NativeListCollector.Collect(new[] { xbox }).Single();

            Assert.IsTrue(record.Rows.All(r => r.Category == null && r.CategoryKind == null), "grouped by what Xbox says: nothing");
            Assert.AreEqual(4, record.Rows.Count(r => r.DisplayedCategory == "The Boating Update"), "the shown grouping is kept for the export");
        }

        [TestMethod]
        public void APsnProvidersOwnTrophyGroupsAreKept()
        {
            var psn = new EstimationSourceGame
            {
                PlayniteGameId = Guid.NewGuid(), Title = "Bloodborne", ProviderKey = "PSN",
                Achievements = Enumerable.Range(0, 10).Select(i => new EstimationSourceAchievement
                {
                    ApiName = "t" + i, NativeTrophyType = "bronze", PlatformCategoryKnown = true,
                    PlatformCategory = i < 6 ? null : "The Old Hunters", PlatformCategoryKind = i < 6 ? null : "DLC",
                    Category = i < 6 ? null : "The Old Hunters", CategoryKind = i < 6 ? null : "DLC"
                }).Concat(new[] { new EstimationSourceAchievement { ApiName = "plat", NativeTrophyType = "platinum" } }).ToList()
            };

            var record = NativeListCollector.Collect(new[] { psn }).Single();

            Assert.AreEqual(4, record.Rows.Count(r => r.Category == "The Old Hunters" && r.CategoryKind == "DLC"));
            Assert.IsTrue(record.Rows.All(r => r.DisplayedCategory == null), "nothing differs, so nothing extra is shown");
        }

        [TestMethod]
        public void GamerscoreListsOverOneBaseBlockAreLeftOutOfTheBlockStatistics()
        {
            NativeSourceList Xbox(int count, int each) => new NativeSourceList
            {
                GameId = Guid.NewGuid(), SourceKey = "Xbox",
                Rows = Enumerable.Range(0, count).Select(i => new NativeSourceRow { ApiName = "x" + i, Points = each }).ToList()
            };

            var profile = CalibrationProfile.FromSources(new List<EstimationSourceGame>(),
                new[] { Xbox(40, 25), Xbox(40, 25), Xbox(50, 40) /* 2,000: DLC mixed in */, Xbox(12, 16) /* 192 */ });

            Assert.AreEqual(1, profile.UnlabelledGamerscoreLists);
            Assert.AreEqual(3, profile.GamerscoreRows.Sum(r => r.Lists), "the three single-block lists are summarised");
            Assert.IsTrue(profile.GamerscoreRows.All(r => r.AverageTotal <= 1000), "no bucket is inflated by the 2,000 list");
        }
    }
}
