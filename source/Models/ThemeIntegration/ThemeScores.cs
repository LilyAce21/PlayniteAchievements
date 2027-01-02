using System;
using System.Collections.Generic;
using PlayniteAchievements.Models.Achievements;
using PlayniteAchievements.Models.Achievements.Scoring;

namespace PlayniteAchievements.Models.ThemeIntegration
{
    /// <summary>
    /// Unlocked trophy grades and scores of one game or the whole library, as themes show them.
    /// Grades come from trophy data only, never from rarity.
    /// </summary>
    public sealed class ThemeScores
    {
        public static readonly ThemeScores Empty = new ThemeScores();

        public bool HasTrophyData { get; set; }
        public int Platinum { get; set; }
        public int Gold { get; set; }
        public int Silver { get; set; }
        public int Bronze { get; set; }
        /// <summary>Grade counts for themes that opt in to rarity where a game has no trophy data.</summary>
        public int GoldOrRarity { get; set; }
        public int SilverOrRarity { get; set; }
        public int BronzeOrRarity { get; set; }
        public bool HasGamerscore { get; set; }
        public int Gamerscore { get; set; }
        public int GamerscoreTotal { get; set; }
        public int CollectionScore { get; set; }
        public int PrestigeScore { get; set; }

        private static readonly int[] TierFloors =
            { 10000000, 5000000, 3000000, 1000000, 500000, 200000, 100000, 75000, 50000, 35000, 20000, 10000, 5000, 3000 };

        private static readonly string[] TierNames =
            { "10M", "5M", "3M", "1M", "500K", "200K", "100K", "75K", "50K", "35K", "20K", "10K", "5K", "3K" };

        /// <summary>The highest Gamerscore milestone reached, as a badge name; "1K" below 3,000.</summary>
        public string GamerscoreTier
        {
            get
            {
                for (var i = 0; i < TierFloors.Length; i++)
                {
                    if (Gamerscore >= TierFloors[i]) return TierNames[i];
                }

                return "1K";
            }
        }

        /// <summary>
        /// Gamerscore is Points of any source (Xbox, Exophase, custom, estimated), except for
        /// providers whose Points are a currency of their own.
        /// </summary>
        public static bool CountsAsGamerscore(string providerKey)
        {
            var family = PointsFamilies.FromProviderKey(providerKey);
            return family != PointsFamilies.Epic && family != PointsFamilies.RetroAchievements;
        }

        public static ThemeScores FromAchievements(IEnumerable<AchievementDetail> achievements)
        {
            var scores = new ThemeScores();
            foreach (var item in achievements ?? new AchievementDetail[0])
            {
                if (item == null) continue;
                var grade = item.TrophyType?.Trim().ToLowerInvariant();
                scores.HasTrophyData |= !string.IsNullOrEmpty(grade);
                var points = item.ThemeGamerscore;
                scores.HasGamerscore |= points > 0;
                scores.GamerscoreTotal += points;
                if (!item.Unlocked) continue;

                if (item.Rarity == RarityTier.Rare || item.Rarity == RarityTier.UltraRare) scores.GoldOrRarity++;
                else if (item.Rarity == RarityTier.Uncommon) scores.SilverOrRarity++;
                else scores.BronzeOrRarity++;

                scores.Gamerscore += points;
                scores.CollectionScore += item.CollectionScore;
                scores.PrestigeScore += item.PrestigeScore;
                if (grade == "platinum") scores.Platinum++;
                else if (grade == "gold") scores.Gold++;
                else if (grade == "silver") scores.Silver++;
                else if (grade == "bronze") scores.Bronze++;
            }

            if (scores.HasTrophyData)
            {
                scores.GoldOrRarity = scores.Gold;
                scores.SilverOrRarity = scores.Silver;
                scores.BronzeOrRarity = scores.Bronze;
            }

            return scores;
        }
    }
}
