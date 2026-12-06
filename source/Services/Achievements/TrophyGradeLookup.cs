using System;
using System.Collections.Generic;
using System.Linq;
using PlayniteAchievements.Services.Database;

namespace PlayniteAchievements.Services.Achievements
{
    /// <summary>
    /// Reads an achievement's Bronze / Silver / Gold / Platinum grade from the merged achievement view,
    /// the same one the achievement lists use: the platform's own grade, an Exophase PlayStation
    /// source's, and the generated (estimated) one. Used off the notification's firing path.
    /// </summary>
    internal static class TrophyGradeLookup
    {
        public static string Find(Guid playniteGameId, string apiName, string displayName)
        {
            try
            {
                var reads = (PlayniteAchievementsPlugin.Instance?.CacheManager as Cache.ICacheReadOptimizations)?.Reads;
                if (reads == null || playniteGameId == Guid.Empty)
                {
                    return string.Empty;
                }

                var query = AchievementQuery.CurrentUser;
                var rows = !string.IsNullOrWhiteSpace(apiName)
                    ? reads.Rows(query.ForAchievements(new[] { new KeyValuePair<Guid, string>(playniteGameId, apiName) }))
                    : reads.Rows(query.ForGames(new[] { playniteGameId }));
                var row = rows?.FirstOrDefault(r => r != null &&
                    (!string.IsNullOrWhiteSpace(apiName) ||
                     string.Equals(r.DisplayName?.Trim(), displayName?.Trim(), StringComparison.OrdinalIgnoreCase)));
                return (row?.TrophyType ?? string.Empty).Trim().ToLowerInvariant();
            }
            catch
            {
                return string.Empty;
            }
        }
    }
}
