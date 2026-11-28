using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PlayniteAchievements.Services.Estimation;

namespace PlayniteAchievements.Tests.Services.Estimation
{
    [TestClass]
    public class NativeStatisticsExportTests
    {
        private static NativeListRecord Trophies(string title, params string[] grades) => new NativeListRecord
        {
            GameId = Guid.NewGuid(), Title = title, Platform = NativePlatform.PlayStation, Origin = "Native",
            Rows = grades.Select((g, i) => new NativeSourceRow { ApiName = "t" + i, TrophyType = g }).ToList()
        };

        private static string[] Lines(string csv) => csv.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);

        [TestMethod]
        public void BaseListRowCountsGradesAndPointsAndLeavesPlatinumOut()
        {
            var csv = NativeStatisticsExport.BuildCsv(new[] { Trophies("Game", "bronze", "bronze", "silver", "gold", "platinum") });
            var lines = Lines(csv);

            Assert.AreEqual(2, lines.Length);
            Assert.AreEqual("Game,Platform,Origin,List,Group,GroupKind,Achievements,Bronze,Silver,Gold,TrophyPoints,Gamerscore,HasPlatinum", lines[0]);
            Assert.AreEqual("Game,PlayStation,Native,,Base,Base,4,2,1,1,150,,yes", lines[1]);
        }

        [TestMethod]
        public void PacksGetTheirOwnRowsAndAListWithPacksGetsATotalRow()
        {
            var record = Trophies("Game", "gold", "silver");
            record.Rows.Add(new NativeSourceRow { ApiName = "p1", TrophyType = "silver", Category = "Frozen Wastes", CategoryKind = "DLC" });
            record.Rows.Add(new NativeSourceRow { ApiName = "p2", TrophyType = "bronze", Category = "Frozen Wastes", CategoryKind = "DLC" });
            record.Rows.Add(new NativeSourceRow { ApiName = "u1", TrophyType = "bronze", Category = "Patch 2", CategoryKind = "Update" });

            var lines = Lines(NativeStatisticsExport.BuildCsv(new[] { record })).Skip(1).ToArray();

            Assert.AreEqual(4, lines.Length);
            Assert.AreEqual("Game,PlayStation,Native,,Base,Base,2,0,1,1,120,,no", lines[0]);
            StringAssert.Contains(lines[1], "Frozen Wastes,DLC,2,1,1,0,45");
            StringAssert.Contains(lines[2], "Patch 2,Update,1,1,0,0,15");
            StringAssert.Contains(lines[3], "Total,Total,5");
        }

        [TestMethod]
        public void XboxRowsSumGamerscoreAndLeaveTrophyColumnsBlank()
        {
            var record = new NativeListRecord
            {
                Title = "Game", Platform = NativePlatform.Xbox, Origin = "Exophase",
                Rows = Enumerable.Range(0, 4).Select(i => new NativeSourceRow { ApiName = "x" + i, Points = 250 }).ToList()
            };

            Assert.AreEqual("Game,Xbox,Exophase,,Base,Base,4,,,,,1000,", Lines(NativeStatisticsExport.BuildCsv(new[] { record }))[1]);
        }

        [TestMethod]
        public void NamesAreEscapedAndCannotStartAFormula()
        {
            var csv = NativeStatisticsExport.BuildCsv(new[] { Trophies("=HYPERLINK(\"x\"), Part \"1\"", "bronze", "bronze", "bronze") });
            StringAssert.Contains(csv, "\"'=HYPERLINK(\"\"x\"\"), Part \"\"1\"\"\"");
        }
    }
}
