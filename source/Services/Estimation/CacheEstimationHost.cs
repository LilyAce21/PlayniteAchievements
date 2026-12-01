using System;
using System.Collections.Generic;
using System.Linq;
using PlayniteAchievements.Services.Cache;
using PlayniteAchievements.Services.Database;
using PlayniteAchievements.Services.Metadata;

namespace PlayniteAchievements.Services.Estimation
{
    /// <summary>Connects the estimation coordinator to the plugin's achievement cache.</summary>
    internal sealed class CacheEstimationHost : IEstimationHost, IEstimationStatisticsHost
    {
        private readonly CacheManager _cache;
        private readonly Func<MetadataSourceSnapshotStore> _snapshots;

        /// <param name="snapshots">Reaches the saved metadata source lists (the plugin's metadata link store), so
        /// statistics can see a game's whole PlayStation or Xbox list. Optional.</param>
        public CacheEstimationHost(CacheManager cache, Func<MetadataSourceSnapshotStore> snapshots = null)
        {
            _cache = cache ?? throw new ArgumentNullException(nameof(cache));
            _snapshots = snapshots;
        }

        /// <summary>
        /// The whole PlayStation and Xbox lists saved by the Exophase sources, one per game, source and named list.
        /// Reads only what is already saved. Empty when there are none or they cannot be read.
        /// </summary>
        public IReadOnlyList<NativeSourceList> LoadSourceLists()
        {
            var saved = _snapshots?.Invoke()?.LoadStatisticsLists();
            if (saved == null)
            {
                return new List<NativeSourceList>();
            }

            var result = new List<NativeSourceList>();
            foreach (var snapshot in saved)
            {
                foreach (var group in snapshot.Rows.GroupBy(r => r.List ?? string.Empty))
                {
                    result.Add(new NativeSourceList
                    {
                        GameId = snapshot.GameId,
                        SourceKey = snapshot.SourceKey,
                        ListName = string.IsNullOrEmpty(group.Key) ? null : group.Key,
                        Rows = group.Select(r => new NativeSourceRow
                        {
                            ApiName = r.ApiName,
                            TrophyType = r.TrophyType,
                            Points = r.Points,
                            Category = r.Category,
                            CategoryKind = r.CategoryKind,
                            Name = r.Name,
                            Description = r.Description
                        }).ToList()
                    });
                }
            }

            return result;
        }

        public IReadOnlyList<Guid> GetGameIds()
        {
            return _cache.GetCachedGameIds()
                .Select(key => Guid.TryParse(key, out var id) ? id : Guid.Empty)
                .Where(id => id != Guid.Empty)
                .Distinct()
                .ToList();
        }

        public EstimationSourceGame LoadSource(Guid playniteGameId)
        {
            return EstimationSourceFactory.From(_cache.LoadGameData(playniteGameId.ToString()));
        }

        public int WriteRows(Guid playniteGameId, string model, IReadOnlyList<EstimatedValueRow> rows)
        {
            return _cache.WriteEstimatedValues(playniteGameId, model, rows);
        }

        public long ClearAll() => _cache.ClearEstimatedValues();
    }
}
