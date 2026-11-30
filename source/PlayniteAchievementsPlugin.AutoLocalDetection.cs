using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Playnite.SDK.Models;
using PlayniteAchievements.Models.Settings;
using PlayniteAchievements.Providers;
using PlayniteAchievements.Providers.Local;
using PlayniteAchievements.Providers.Steam;
using PlayniteAchievements.Services.GameCustomData;

namespace PlayniteAchievements
{
    /// <summary>
    /// Switches a Steam game to the Local provider when an emulator save (Goldberg/GSE, OnlineFix,
    /// CODEX, EMPRESS, SmartSteamEmu) exists for it, at game start or when it appears during play.
    /// </summary>
    /// <remarks>
    /// Kept cheap on purpose: only Steam-library games with no unlocked achievements, no provider
    /// override and no Local folder override are watched, only while they run, and each check is a
    /// handful of directory lookups (see LocalSavesProvider.TryFindEmulatorSaveFolder). The watch
    /// ends as soon as the game stops, the game earns an achievement, or the switch happens.
    /// </remarks>
    public partial class PlayniteAchievementsPlugin
    {
        private static readonly TimeSpan AutoLocalDetectionInterval = TimeSpan.FromSeconds(15);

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

                if (!SteamGameIdentity.TryGetPositiveId(game.GameId, out var appId))
                {
                    return;
                }

                var localProvider = Providers?.OfType<LocalSavesProvider>().FirstOrDefault();
                if (localProvider == null || !IsEligibleForAutoLocalDetection(game, localProvider))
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

                var appIdText = appId.ToString(System.Globalization.CultureInfo.InvariantCulture);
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
        /// A game is only watched while the user has not chosen anything for it: not excluded, no
        /// provider override, no Local folder override, and nothing unlocked yet.
        /// </summary>
        private bool IsEligibleForAutoLocalDetection(Game game, LocalSavesProvider localProvider)
        {
            if (GameCustomDataLookup.IsExcludedFromRefreshes(game.Id) ||
                GameCustomDataLookup.TryGetProviderOverride(game.Id, out _) ||
                localProvider.HasLocalFolderOverride(game))
            {
                return false;
            }

            var data = _achievementDataService?.GetGameAchievementData(game.Id);
            return data?.Achievements?.Any(achievement => achievement?.Unlocked == true) != true;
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
                    if (localProvider.TryFindEmulatorSaveFolder(game, appId, out var folder))
                    {
                        // The user may have chosen something, or the game may have unlocked
                        // something through Steam, since the watch began.
                        if (!IsEligibleForAutoLocalDetection(game, localProvider))
                        {
                            return;
                        }

                        _logger?.Info($"[AutoLocal] Emulator save found for '{game.Name}' at '{folder}'. Switching to Local.");
                        SwitchGameToLocalFromAutoDetection(game);
                        return;
                    }

                    await Task.Delay(AutoLocalDetectionInterval, token).ConfigureAwait(false);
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

        private void SwitchGameToLocalFromAutoDetection(Game game)
        {
            var dispatcher = PlayniteApi?.MainView?.UIDispatcher ?? System.Windows.Application.Current?.Dispatcher;
            Action apply = () =>
            {
                try
                {
                    _achievementOverridesService?.SetProviderOverride(
                        game.Id,
                        new ProviderOverrideData { ProviderKey = "Local", Value = null });

                    // The monitor registered the game under Steam when it started; restart it so
                    // it follows the new provider for the rest of the session.
                    _inGameMonitor?.Stop(game);
                    RefreshGameAfterLocalOverride(game);
                    _inGameMonitor?.Start(game);
                }
                catch (Exception ex)
                {
                    _logger?.Debug(ex, $"Failed to switch '{game?.Name}' to Local.");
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
