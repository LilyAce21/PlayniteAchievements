using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Linq;
using Playnite.SDK.Models;
using PlayniteAchievements.Providers.Steam;

namespace PlayniteAchievements.Providers.Local
{
    public partial class LocalSavesProvider : Services.Refresh.IEmulatorSaveSource
    {
        /// <summary>
        /// The emulator whose save a Local game's unlocks are read from. Only emulators that keep
        /// their saves in a folder named for the emulator are listed; portable setups that name the
        /// save in an ini beside the game (ALI213, valve.ini, tenoke.ini and the like) and the
        /// registry-based ones are not recognized here.
        /// </summary>
        internal enum LocalTrackingSource
        {
            Unknown = 0,
            Goldberg,
            OnlineFix,
            Codex,
            Rune,
            Cpy,
            Rld,
            Razor1911,
            Skidrow,
            Empress,
            SmartSteamEmu,
            CreamApi,
            Darksiders,
            NemirtingasEpic
        }

        // Folder name -> emulator. The first match wins; names are compared whole, case-insensitively.
        private static readonly (string Segment, LocalTrackingSource Source)[] TrackingSourceSegments =
        {
            ("GSE Saves", LocalTrackingSource.Goldberg),
            ("Goldberg SteamEmu Saves", LocalTrackingSource.Goldberg),
            ("OnlineFix", LocalTrackingSource.OnlineFix),
            ("CODEX", LocalTrackingSource.Codex),
            ("RUNE", LocalTrackingSource.Rune),
            ("CPY", LocalTrackingSource.Cpy),
            ("RLD!", LocalTrackingSource.Rld),
            (".1911", LocalTrackingSource.Razor1911),
            ("SKIDROW", LocalTrackingSource.Skidrow),
            ("EMPRESS", LocalTrackingSource.Empress),
            ("SmartSteamEmu", LocalTrackingSource.SmartSteamEmu),
            ("CreamAPI", LocalTrackingSource.CreamApi),
            ("DARKSiDERS", LocalTrackingSource.Darksiders),
            ("NemirtingasEpicEmu", LocalTrackingSource.NemirtingasEpic)
        };

        private static readonly TimeSpan EmulatorSaveProbeLifetime = TimeSpan.FromSeconds(10);
        private readonly ConcurrentDictionary<Guid, Tuple<DateTime, bool>> _emulatorSaveProbes =
            new ConcurrentDictionary<Guid, Tuple<DateTime, bool>>();

        /// <summary>
        /// Names the emulator from the folders a save path runs through. Steam's own folders and
        /// anything unrecognized come back as <see cref="LocalTrackingSource.Unknown"/>.
        /// </summary>
        internal static LocalTrackingSource ClassifyTrackingSource(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return LocalTrackingSource.Unknown;
            }

            foreach (var entry in TrackingSourceSegments)
            {
                if (ContainsPathSegment(path, entry.Segment))
                {
                    return entry.Source;
                }
            }

            return LocalTrackingSource.Unknown;
        }

        /// <summary>
        /// The emulator the game's resolved Local save belongs to, or Unknown when no save resolves.
        /// Honors a folder override and the cached folder lookup; Epic games are matched through the
        /// Nemirtingas Epic emulator's saves.
        /// </summary>
        internal LocalTrackingSource GetTrackingSource(Game game)
        {
            if (game == null)
            {
                return LocalTrackingSource.Unknown;
            }

            string appId = null;
            if (SteamGameIdentity.TryGetSteamAppId(game, out var steamAppId))
            {
                appId = steamAppId.ToString(CultureInfo.InvariantCulture);
            }

            if (TryResolveLocalFolder(game, appId, out var folder, out _, out _, out _) &&
                !string.IsNullOrWhiteSpace(folder))
            {
                var source = ClassifyTrackingSource(ResolveAchievementFilePath(folder, "achievements.json") ?? folder);
                if (source != LocalTrackingSource.Unknown)
                {
                    return source;
                }
            }

            if (TryResolveNemirtingasPaths(game, out _, out var nemirtingasSave) &&
                ClassifyTrackingSource(nemirtingasSave) == LocalTrackingSource.NemirtingasEpic)
            {
                return LocalTrackingSource.NemirtingasEpic;
            }

            return LocalTrackingSource.Unknown;
        }

        /// <summary>
        /// A cheap, uncached look for a game's emulator save: for each known save root, one folder
        /// named after the App ID. Deliberately not the full folder discovery: it never walks the
        /// disk recursively, ignores the Steam appcache and the install folder (a generated
        /// steam_settings\achievements.json there is a schema, not an unlock file), and accepts
        /// only a folder that belongs to a recognized emulator. It skips the folder cache because
        /// that cache can hold an empty answer from before the save file was created.
        /// </summary>
        internal bool TryFindEmulatorSaveFolder(Game game, string appId, out string folder)
        {
            folder = null;
            if (game == null || string.IsNullOrWhiteSpace(appId))
            {
                return false;
            }

            var excluded = GetExcludedLocalPathEntries(game).ToList();
            foreach (var root in GetLocalRootPaths(game))
            {
                if (string.IsNullOrWhiteSpace(root) || IsPathExcludedFromLocalScan(root, excluded))
                {
                    continue;
                }

                try
                {
                    if (!Directory.Exists(root))
                    {
                        continue;
                    }

                    var rootName = Path.GetFileName(
                        root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    var candidate = string.Equals(rootName, appId, StringComparison.OrdinalIgnoreCase)
                        ? root
                        : Path.Combine(root, appId);
                    if (IsPathExcludedFromLocalScan(candidate, excluded) ||
                        !Directory.Exists(candidate) ||
                        ClassifyTrackingSource(candidate) == LocalTrackingSource.Unknown ||
                        !HasLocalAchievementFiles(candidate))
                    {
                        continue;
                    }

                    folder = candidate;
                    return true;
                }
                catch (Exception ex)
                {
                    Log($"AUTO-DETECT ERROR: root={root} msg={ex.Message}");
                }
            }

            return false;
        }

        /// <summary>
        /// Whether a Steam-library game currently has an emulator save, for Automatic provider
        /// selection. The answer is remembered for a few seconds because provider resolution runs
        /// for every game on every refresh planning pass and again for the in-game monitor.
        /// False for games the user has pointed at a Local folder themselves; that is their choice.
        /// </summary>
        internal bool HasEmulatorSave(Game game)
        {
            if (game == null || game.Id == Guid.Empty ||
                !SteamGameIdentity.TryGetSteamAppId(game, out var appId) ||
                HasLocalFolderOverride(game))
            {
                return false;
            }

            var now = DateTime.UtcNow;
            if (_emulatorSaveProbes.TryGetValue(game.Id, out var probe) &&
                now - probe.Item1 < EmulatorSaveProbeLifetime)
            {
                return probe.Item2;
            }

            var found = TryFindEmulatorSaveFolder(game, appId.ToString(CultureInfo.InvariantCulture), out _);
            _emulatorSaveProbes[game.Id] = Tuple.Create(now, found);
            return found;
        }

        bool Services.Refresh.IEmulatorSaveSource.AutoSelectsForEmulatorSaves =>
            ProviderRegistry.Settings<LocalSettings>()?.AutoDetectLocalTracking == true;

        bool Services.Refresh.IEmulatorSaveSource.HasEmulatorSave(Game game) => HasEmulatorSave(game);

        /// <summary>Drops the remembered answer so the next <see cref="HasEmulatorSave"/> looks at the disk.</summary>
        internal void ForgetEmulatorSaveProbe(Guid gameId)
        {
            _emulatorSaveProbes.TryRemove(gameId, out _);
        }

        /// <summary>True when the game has a Local save folder override, which means the user already chose.</summary>
        internal bool HasLocalFolderOverride(Game game)
        {
            return game != null && TryGetExpandedFolderOverride(game, out _);
        }
    }
}
