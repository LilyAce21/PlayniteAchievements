using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Playnite.SDK.Models;
using PlayniteAchievements.Providers.Steam;

namespace PlayniteAchievements.Providers.Local
{
    public partial class LocalSavesProvider
    {
        /// <summary>
        /// The emulator family a game's local achievement save belongs to. Used for the per-source
        /// library tags and to decide whether a save folder is an emulator save at all.
        /// </summary>
        internal enum LocalTrackingSource
        {
            Unknown = 0,
            Goldberg,
            OnlineFix,
            Codex,
            Empress,
            SmartSteamEmu
        }

        /// <summary>
        /// Names the emulator family from the folders a save path runs through. Steam's own
        /// folders and anything unrecognized come back as <see cref="LocalTrackingSource.Unknown"/>.
        /// </summary>
        internal static LocalTrackingSource ClassifyTrackingSource(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return LocalTrackingSource.Unknown;
            }

            if (ContainsPathSegment(path, "GSE Saves") || ContainsPathSegment(path, "Goldberg SteamEmu Saves"))
            {
                return LocalTrackingSource.Goldberg;
            }

            if (ContainsPathSegment(path, "OnlineFix"))
            {
                return LocalTrackingSource.OnlineFix;
            }

            if (ContainsPathSegment(path, "CODEX"))
            {
                return LocalTrackingSource.Codex;
            }

            if (ContainsPathSegment(path, "EMPRESS"))
            {
                return LocalTrackingSource.Empress;
            }

            if (ContainsPathSegment(path, "SmartSteamEmu"))
            {
                return LocalTrackingSource.SmartSteamEmu;
            }

            return LocalTrackingSource.Unknown;
        }

        /// <summary>
        /// The emulator family the game's resolved Local save belongs to, or Unknown when no save
        /// resolves. Honors a folder override and the cached folder lookup.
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

            if (!TryResolveLocalFolder(game, appId, out var folder, out _, out _, out _) ||
                string.IsNullOrWhiteSpace(folder))
            {
                return LocalTrackingSource.Unknown;
            }

            return ClassifyTrackingSource(ResolveAchievementFilePath(folder, "achievements.json") ?? folder);
        }

        /// <summary>
        /// A cheap, uncached look for a game's emulator save: for each known save root, one folder
        /// named after the App ID. Deliberately not the full folder discovery: it never walks the
        /// disk recursively, ignores the Steam appcache and the install folder (a generated
        /// steam_settings\achievements.json there is a schema, not an unlock file), and accepts
        /// only a folder that belongs to a recognized emulator family. It skips the folder cache
        /// because that cache can hold an empty answer from before the save file was created.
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

        /// <summary>True when the game has a Local save folder override, which means the user already chose.</summary>
        internal bool HasLocalFolderOverride(Game game)
        {
            return game != null && TryGetExpandedFolderOverride(game, out _);
        }
    }
}
