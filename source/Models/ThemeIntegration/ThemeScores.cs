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
        public bool HasGamerscore { get; set; }
        public int Gamerscore { get; set; }
        public int GamerscoreTotal { get; set; }
        public int CollectionScore { get; set; }
        public int PrestigeScore { get; set; }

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

                scores.Gamerscore += points;
                scores.CollectionScore += item.CollectionScore;
                scores.PrestigeScore += item.PrestigeScore;
                if (grade == "platinum") scores.Platinum++;
                else if (grade == "gold") scores.Gold++;
                else if (grade == "silver") scores.Silver++;
                else if (grade == "bronze") scores.Bronze++;
            }

            return scores;
        }
    }
}
