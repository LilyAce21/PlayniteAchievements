using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PlayniteAchievements.Models.Achievements;
using PlayniteAchievements.Services.Database;
using SqlNado;

namespace PlayniteAchievements.SqlNado.Tests
{
    /// <summary>
    /// Runs the estimated layer's guarded statements against the real schema. They join the custom layer table by name, and
    /// that name changed when the custom layer moved (AchievementOverrides to CustomLayerAchievements), so a rename like
    /// that has to fail here, in a test, and not on the user's first Generate.
    /// </summary>
    [TestClass]
    public class EstimatedLayerWriterTests
    {
        private static readonly Guid GameGuid = Guid.Parse("0b7d2f0e-4c41-4c55-9a43-3f1c2a6e8d11");

        private sealed class EstimateRow
        {
            public string ApiName { get; set; }
            public int? Points { get; set; }
            public string TrophyType { get; set; }
        }

        private static List<EstimatedValueRow> Rows(params string[] apiNames) =>
            apiNames.Select(n => new EstimatedValueRow { ApiName = n, Points = 100, PointsReason = "p", TrophyType = "gold", TrophyReason = "t", Confidence = 0.9 }).ToList();

        private static Dictionary<string, EstimateRow> Stored(SQLiteDatabase db) =>
            db.Load<EstimateRow>(
                @"SELECT ad.ApiName AS ApiName, e.Points AS Points, e.TrophyType AS TrophyType
                  FROM AchievementEstimatedLayer e JOIN PlatformDefinitions ad ON ad.Id = e.AchievementDefinitionId;")
              .ToDictionary(r => r.ApiName, StringComparer.OrdinalIgnoreCase);

        private static void Definition(SQLiteDatabase db, string apiName, int? points = null, string trophyType = null)
        {
            db.ExecuteNonQuery(
                @"INSERT INTO PlatformDefinitions (GameId, ApiName, DisplayName, Points, TrophyType, CreatedUtc, UpdatedUtc)
                  VALUES (1, ?, ?, ?, ?, '', '');",
                apiName, apiName, points, trophyType);
        }

        [TestMethod]
        public void Write_StoresEstimatesOnlyWhereNoLayerSuppliesTheSlot()
        {
            WithDatabase(db =>
            {
                Definition(db, "free");
                Definition(db, "platform", points: 50, trophyType: "silver");
                Definition(db, "metadata");
                Definition(db, "userSet");
                Definition(db, "userCleared");

                var metadataId = db.ExecuteScalar<long>("SELECT Id FROM PlatformDefinitions WHERE ApiName = 'metadata';");
                db.ExecuteNonQuery(AchievementLayerSql.InsertSql, metadataId, null, null, null, null, 25, "bronze", null, null, null, null, null, null, 0L);
                db.ExecuteNonQuery(
                    @"INSERT INTO CustomLayerAchievements (PlayniteGameId, ApiName, Points, TrophyType, UpdatedUtc) VALUES (?, 'userSet', 15, 'silver', '');",
                    GameGuid.ToString());
                db.ExecuteNonQuery(
                    @"INSERT INTO CustomLayerAchievements (PlayniteGameId, ApiName, Cleared, UpdatedUtc) VALUES (?, 'userCleared', ?, '');",
                    GameGuid.ToString(), (long)(AchievementField.Points | AchievementField.TrophyType));

                var written = EstimatedLayerWriter.Write(db, GameGuid, "model", Rows("free", "platform", "metadata", "userSet", "userCleared"));

                var stored = Stored(db);
                Assert.AreEqual(2, written, "one Gamerscore and one trophy grade, both for the free slot");
                Assert.AreEqual(1, stored.Count, "only the free achievement has an estimate");
                Assert.AreEqual(100, stored["free"].Points);
                Assert.AreEqual("gold", stored["free"].TrophyType);
            });
        }

        [TestMethod]
        public void PurgeSuperseded_DropsAnEstimateOnceANativeOrUserValueArrives()
        {
            WithDatabase(db =>
            {
                Definition(db, "a");
                Definition(db, "b");
                Definition(db, "c");
                EstimatedLayerWriter.Write(db, GameGuid, "model", Rows("a", "b", "c"));
                Assert.AreEqual(3, Stored(db).Count);

                db.ExecuteNonQuery("UPDATE PlatformDefinitions SET Points = 10, TrophyType = 'bronze' WHERE ApiName = 'a';");
                db.ExecuteNonQuery(
                    @"INSERT INTO CustomLayerAchievements (PlayniteGameId, ApiName, Points, TrophyType, UpdatedUtc) VALUES (?, 'b', 20, 'silver', '');",
                    GameGuid.ToString());
                EstimatedLayerWriter.PurgeSuperseded(db);

                var stored = Stored(db);
                CollectionAssert.AreEquivalent(new[] { "c" }, stored.Keys.ToList(), "the estimates native and user values replaced are gone");
            });
        }

        [TestMethod]
        public void ClearAll_DeletesEstimatesAndNeverTouchesNativeData()
        {
            WithDatabase(db =>
            {
                Definition(db, "native", points: 50, trophyType: "gold");
                Definition(db, "free");
                EstimatedLayerWriter.Write(db, GameGuid, "model", Rows("native", "free"));

                var cleared = EstimatedLayerWriter.ClearAll(db);

                Assert.AreEqual(1, cleared);
                Assert.AreEqual(0, Stored(db).Count);
                Assert.AreEqual(50, db.ExecuteScalar<long>("SELECT Points FROM PlatformDefinitions WHERE ApiName = 'native';"));
                Assert.AreEqual("gold", db.ExecuteScalar<string>("SELECT TrophyType FROM PlatformDefinitions WHERE ApiName = 'native';"));
            });
        }

        private static void WithDatabase(Action<SQLiteDatabase> test)
        {
            var path = Path.Combine(Path.GetTempPath(), "playach-estimated-" + Guid.NewGuid().ToString("N") + ".db");
            try
            {
                using (var db = new SQLiteDatabase(
                    path,
                    SQLiteOpenOptions.SQLITE_OPEN_READWRITE |
                    SQLiteOpenOptions.SQLITE_OPEN_CREATE |
                    SQLiteOpenOptions.SQLITE_OPEN_FULLMUTEX))
                {
                    db.ExecuteNonQuery(@"CREATE TABLE PlatformDefinitions (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        GameId INTEGER NOT NULL,
                        ApiName TEXT NOT NULL COLLATE NOCASE,
                        DisplayName TEXT NULL,
                        Description TEXT NULL,
                        UnlockedIconPath TEXT NULL,
                        LockedIconPath TEXT NULL,
                        Points INTEGER NULL,
                        ScaledPoints INTEGER NULL,
                        Category TEXT NOT NULL DEFAULT 'Default',
                        Tags TEXT NULL,
                        CategoryKind TEXT NULL,
                        TrophyType TEXT NULL,
                        Hidden INTEGER NOT NULL DEFAULT 0,
                        IsCapstone INTEGER NOT NULL DEFAULT 0,
                        GlobalPercentUnlocked REAL NULL,
                        Rarity TEXT NOT NULL DEFAULT 'Common',
                        ProgressMax INTEGER NULL,
                        MetadataOrder INTEGER NULL,
                        CreatedUtc TEXT NOT NULL,
                        UpdatedUtc TEXT NOT NULL);");
                    db.ExecuteNonQuery(@"CREATE TABLE Games (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        PlayniteGameId TEXT NULL,
                        GameName TEXT NULL,
                        ProviderKey TEXT NULL);");
                    db.ExecuteNonQuery("INSERT INTO Games (Id, PlayniteGameId, GameName, ProviderKey) VALUES (1, '" + GameGuid.ToString() + "', 'Game', 'Steam');");
                    AchievementLayerSql.EnsureCustomLayerTables(db);
                    db.ExecuteNonQuery(AchievementLayerSql.CreateTableSql);
                    db.ExecuteNonQuery(AchievementLayerSql.CreateTriggerSql);
                    db.ExecuteNonQuery(AchievementEstimatedLayerSql.CreateTableSql);
                    db.ExecuteNonQuery(AchievementEstimatedLayerSql.CreateTriggerSql);

                    test(db);
                }
            }
            finally
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
        }
    }
}
