using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Playnite.SDK.Models;
using PlayniteAchievements.Providers;
using PlayniteAchievements.Providers.Local;
using PlayniteAchievements.Providers.Steam;
using PlayniteAchievements.Services.GameCustomData;

namespace PlayniteAchievements
{
    /// <summary>
    /// Notices an emulator save that appears while a Steam-library game is running.
    /// </summary>
    /// <remarks>
    /// Choosing Local for such a game is Automatic's job (TargetSelectionResolver), and it already
    /// does so at launch if the save exists. This only covers a save created after launch, such as
    /// Goldberg writing achievements.json on the first unlock. It is kept cheap: only Steam-library
    /// games set to Automatic with nothing earned yet and no save yet are watched, only while they
    /// run, and each check is a handful of directory lookups (every few seconds). The watch ends when the game stops,
    /// an achievement is earned, or the save is found.
    /// </remarks>
    public partial class PlayniteAchievementsPlugin
    {
        private static readonly TimeSpan AutoLocalDetectionInterval = TimeSpan.FromSeconds(5);

        private readonly object _autoLocalGate = new object();
        private readonly Dictionary<Guid, CancellationTokenSource> _autoLocalWatches =
            new Dictionary<Guid, CancellationTokenSource>();

        private void StartAutoLocalDetection(Game game)
        {
            try
            {
                if (game == null || game.Id == Guid.Empty || game.PluginId != SteamGameIdentity.SteamPluginId)
                {
                    return;
                }

                var settings = ProviderRegistry.Settings<LocalSettings>();
                if (settings == null || !settings.IsEnabled || !settings.AutoDetectLocalTracking)
                {
                    return;
                }

                if (!SteamGameIdentity.TryGetSteamAppId(game, out var appId))
                {
                    return;
                }

                var localProvider = Providers?.OfType<LocalSavesProvider>().FirstOrDefault();
                if (localProvider == null || !IsEligibleForAutoLocalDetection(game, localProvider))
                {
                    return;
                }

                // A save that already exists is picked up by Automatic when the game starts.
                if (localProvider.HasEmulatorSave(game))
                {
                    return;
                }

                CancellationTokenSource cts;
                lock (_autoLocalGate)
                {
                    if (_autoLocalWatches.ContainsKey(game.Id))
                    {
                        return;
                    }

                    cts = new CancellationTokenSource();
                    _autoLocalWatches[game.Id] = cts;
                }

                var appIdText = appId.ToString(CultureInfo.InvariantCulture);
                _ = Task.Run(() => RunAutoLocalDetectionAsync(game, appIdText, localProvider, cts.Token));
            }
            catch (Exception ex)
            {
                _logger?.Debug(ex, "Failed to start automatic Local detection.");
            }
        }

        private void StopAutoLocalDetection(Game game)
        {
            if (game == null)
            {
                return;
            }

            CancellationTokenSource cts;
            lock (_autoLocalGate)
            {
                if (!_autoLocalWatches.TryGetValue(game.Id, out cts))
                {
                    return;
                }

                _autoLocalWatches.Remove(game.Id);
            }

            try
            {
                cts.Cancel();
                cts.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        /// <summary>
        /// Watched only while the game is on Automatic, not excluded, has no Local folder chosen,
        /// and has nothing earned from any source.
        /// </summary>
        private bool IsEligibleForAutoLocalDetection(Game game, LocalSavesProvider localProvider)
        {
            if (GameCustomDataLookup.IsExcludedFromRefreshes(game.Id) ||
                GameCustomDataLookup.TryGetProviderOverride(game.Id, out _) ||
                !string.IsNullOrWhiteSpace(_achievementOverridesService?.GetPreferredProviderOverride(game.Id)) ||
                localProvider.HasLocalFolderOverride(game))
            {
                return false;
            }

            var unlocked = _achievementDataService?.GetGameAchievementData(game.Id)?.UnlockedCount ?? 0;
            return unlocked == 0;
        }

        private async Task RunAutoLocalDetectionAsync(
            Game game,
            string appId,
            LocalSavesProvider localProvider,
            CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(AutoLocalDetectionInterval, token).ConfigureAwait(false);

                    // Something was earned (from any source) or the user made a choice: stop for good.
                    if (!IsEligibleForAutoLocalDetection(game, localProvider))
                    {
                        return;
                    }

                    if (localProvider.TryFindEmulatorSaveFolder(game, appId, out var folder))
                    {
                        _logger?.Info($"[AutoLocal] Emulator save appeared for '{game.Name}' at '{folder}'. Handing the game to Local.");
                        localProvider.ForgetEmulatorSaveProbe(game.Id);
                        HandGameToLocalAfterDetection(game);
                        return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _logger?.Debug(ex, $"Automatic Local detection failed for '{game?.Name}'.");
            }
            finally
            {
                StopAutoLocalDetection(game);
            }
        }

        /// <summary>
        /// The save now exists, so provider resolution answers Local. The running game was
        /// registered with the in-game monitor under Steam; reconfiguring re-resolves it onto Local
        /// while keeping the session's start time, so the unlock that created the save (stamped
        /// after the session began) is still announced. No refresh is queued here on purpose: a
        /// refresh that recorded the unlock first would leave the monitor nothing new to announce.
        /// The monitor's own refresh prong is pulled forward instead: it reads the save, announces
        /// the unlock, and writes Local data, after which the monitor attaches the file watcher
        /// that makes every later unlock in the session near-instant.
        /// Nothing is stored as an override and cached data is left alone.
        /// </summary>
        private void HandGameToLocalAfterDetection(Game game)
        {
            var dispatcher = PlayniteApi?.MainView?.UIDispatcher ?? System.Windows.Application.Current?.Dispatcher;
            Action apply = () =>
            {
                try
                {
                    _inGameMonitor?.Reconfigure();
                    _inGameMonitor?.RequestImmediateRefresh(game);
                }
                catch (Exception ex)
                {
                    _logger?.Debug(ex, $"Failed to hand '{game?.Name}' to Local.");
                }
            };

            if (dispatcher != null)
            {
                dispatcher.BeginInvoke(apply);
            }
            else
            {
                apply();
            }
        }
    }
}
