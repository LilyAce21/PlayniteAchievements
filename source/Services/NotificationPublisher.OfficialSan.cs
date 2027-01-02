using ForkLog = PlayniteAchievements.Services.Logging.ForkLogger;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Wpf;
using Newtonsoft.Json.Linq;
using Playnite.SDK.Models;
using PlayniteAchievements.Models.Achievements;
using PlayniteAchievements.Models.Achievements.Scoring;
using PlayniteAchievements.Models.Settings;
using PlayniteAchievements.Services.UI;
using PlayniteAchievements.Providers.Local;
using PlayniteAchievements.Services.Notifications;

namespace PlayniteAchievements.Services
{
    /// <summary>
    /// The "official SAN" notification template: an imported Steam Achievement Notifier (.san)
    /// theme is drawn by SAN's own notification page (its HTML, CSS, animations and every
    /// customisation value) inside a transparent WebView2, filled with Playnite Achievements'
    /// data. Nothing of the theme is replaced by Playnite elements.
    /// </summary>
    public partial class NotificationPublisher
    {
        private static readonly Dictionary<string, AchievementUnlockNotificationItem> OfficialSanContext =
            new Dictionary<string, AchievementUnlockNotificationItem>(StringComparer.OrdinalIgnoreCase);

        private static string OfficialSanContextKey(string gameName, string achievementName)
        {
            return $"{(gameName ?? string.Empty).Trim()}|{(achievementName ?? string.Empty).Trim()}";
        }

        private static void RememberOfficialSanContext(string gameName, AchievementUnlockNotificationItem item)
        {
            if (item == null)
            {
                return;
            }

            lock (OfficialSanContext)
            {
                OfficialSanContext[OfficialSanContextKey(gameName, item.Name)] = item;
            }
        }

        private static AchievementUnlockNotificationItem TakeOfficialSanContext(string gameName, string achievementName)
        {
            lock (OfficialSanContext)
            {
                var key = OfficialSanContextKey(gameName, achievementName);
                if (OfficialSanContext.TryGetValue(key, out var item))
                {
                    OfficialSanContext.Remove(key);
                    return item;
                }
            }

            return null;
        }

        /// <summary>
        /// Writes the slot's style overrides over the theme's customisation and returns the ones the
        /// host page implements itself (not SAN keys). Unknown keys and unparseable values are skipped.
        /// </summary>
        private static JObject ApplySanStyleOverrides(JObject customisation, OfficialSanSlot slot)
        {
            var extras = new JObject();
            var overrides = slot?.StyleOverrides;
            if (customisation == null || overrides == null || overrides.Count == 0)
            {
                return extras;
            }

            foreach (var pair in overrides)
            {
                var option = SanStyleCatalog.Find(pair.Key);
                var token = option?.ToToken(pair.Value);
                if (token == null)
                {
                    continue;
                }

                if (option.IsPluginExtra)
                {
                    extras[option.Key] = token;
                }
                else
                {
                    customisation[option.Key] = token;
                }
            }

            return extras;
        }

        /// <summary>
        /// The theme's own customisation values (with SAN's defaults filled in), for the style
        /// editor to show beside each override. Null when the theme cannot be read.
        /// </summary>
        internal static JObject TryLoadSanBaseline(string themePath)
        {
            try
            {
                var runtimeRoot = OfficialSanThemeService.FindRuntimeRoot(GetPluginAssemblyDirectory());
                if (string.IsNullOrWhiteSpace(runtimeRoot) || string.IsNullOrWhiteSpace(themePath))
                {
                    return null;
                }

                return OfficialSanThemeService.Load(themePath, runtimeRoot, OfficialSanCacheRoot()).Customisation;
            }
            catch
            {
                return null;
            }
        }

        private static string OfficialSanCacheRoot()
        {
            return Path.Combine(Path.GetTempPath(), "PlayniteAchievements", "SANcache");
        }

        private static string PositionToSan(LocalUnlockOverlayPosition position)
        {
            switch (position)
            {
                case LocalUnlockOverlayPosition.TopLeft: return "top-left";
                case LocalUnlockOverlayPosition.BottomRight: return "bottom-right";
                case LocalUnlockOverlayPosition.BottomLeft: return "bottom-left";
                case LocalUnlockOverlayPosition.TopCenter: return "center-top";
                case LocalUnlockOverlayPosition.BottomCenter: return "center-bottom";
                default: return "top-right";
            }
        }

        private static LocalUnlockOverlayPosition SanToPosition(string san)
        {
            var value = (san ?? string.Empty).Trim().ToLowerInvariant();
            switch (value)
            {
                case "center-top": return LocalUnlockOverlayPosition.TopCenter;
                case "top-right":
                case "middle-right": return LocalUnlockOverlayPosition.TopRight;
                case "bottom-right": return LocalUnlockOverlayPosition.BottomRight;
                case "top-left":
                case "middle-left": return LocalUnlockOverlayPosition.TopLeft;
                case "bottom-left": return LocalUnlockOverlayPosition.BottomLeft;
                default: return LocalUnlockOverlayPosition.BottomCenter;
            }
        }

        private static PlayniteAchievements.Models.Settings.ToastScreenCorner ToCaptureCorner(LocalUnlockOverlayPosition position)
        {
            switch (position)
            {
                case LocalUnlockOverlayPosition.TopLeft: return PlayniteAchievements.Models.Settings.ToastScreenCorner.TopLeft;
                case LocalUnlockOverlayPosition.TopCenter: return PlayniteAchievements.Models.Settings.ToastScreenCorner.TopCenter;
                case LocalUnlockOverlayPosition.BottomLeft: return PlayniteAchievements.Models.Settings.ToastScreenCorner.BottomLeft;
                case LocalUnlockOverlayPosition.BottomCenter: return PlayniteAchievements.Models.Settings.ToastScreenCorner.BottomCenter;
                case LocalUnlockOverlayPosition.BottomRight: return PlayniteAchievements.Models.Settings.ToastScreenCorner.BottomRight;
                default: return PlayniteAchievements.Models.Settings.ToastScreenCorner.TopRight;
            }
        }

        /// <summary>
        /// How much of each edge of the live window's monitor the work area gives up, in physical
        /// pixels: the taskbar, or any other reserved strip. The live card sits against the work
        /// area, so a game that fills the monitor shows it that far in from the screen edge.
        /// </summary>
        private static void ReadMonitorEdgeReserve(Window window, out double left, out double top, out double right, out double bottom)
        {
            left = top = right = bottom = 0;
            try
            {
                var hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;
                var monitor = MonitorFromWindow(hwnd, MonitorDefaultToPrimary);
                if (monitor == IntPtr.Zero)
                {
                    return;
                }

                var info = new MonitorInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf(typeof(MonitorInfo)) };
                if (!GetMonitorInfo(monitor, ref info))
                {
                    return;
                }

                left = Math.Max(0, info.Work.Left - info.Monitor.Left);
                top = Math.Max(0, info.Work.Top - info.Monitor.Top);
                right = Math.Max(0, info.Monitor.Right - info.Work.Right);
                bottom = Math.Max(0, info.Monitor.Bottom - info.Work.Bottom);
            }
            catch
            {
            }
        }

        /// <summary>Time SAN needs to animate a card out after its display time ends.</summary>
        private const double SanExitAnimationMs = 700;

        private static readonly SanNotificationScheduler SanScheduler = new SanNotificationScheduler();

        private SanNotificationScheduler.Policy ReadSanStackPolicy()
        {
            var persisted = _settings?.Persisted;
            return new SanNotificationScheduler.Policy
            {
                MaxStacked = persisted?.MaxConcurrentToasts ?? 3,
                StackCommon = persisted?.SanStackCommon ?? true,
                StackUncommon = persisted?.SanStackUncommon ?? true,
                StackRare = persisted?.SanStackRare ?? false,
                StackUltraRare = persisted?.SanStackUltraRare ?? false,
                StackCapstone = persisted?.SanStackCapstone ?? false,
                StackCompletion = persisted?.SanStackCompletion ?? false,
                SkipCompletionWithCapstone = persisted?.SanSkipCompletionWithCapstone ?? false
            };
        }

        private static readonly Random SanRandom = new Random();
        private static readonly List<System.Windows.Media.MediaPlayer> ActiveSanPlayers = new List<System.Windows.Media.MediaPlayer>();

        private static string OfficialSanProfileKey(AchievementUnlockNotificationItem context, RarityTier tier)
        {
            if (context != null && context.IsCompletion)
            {
                return "completion";
            }

            if (context != null && context.IsCapstone)
            {
                return "capstone";
            }

            switch (tier)
            {
                case RarityTier.UltraRare: return "ultrarare";
                case RarityTier.Rare: return "rare";
                case RarityTier.Uncommon: return "uncommon";
                default: return "common";
            }
        }

        /// <summary>
        /// The profile for an unlock. In trophy mode a normal achievement takes the profile of its trophy grade
        /// (Bronze / Silver / Gold) rather than of its rarity; a capstone stays the Platinum (Capstone) profile
        /// and full completion the Mythic (Completion) one. The grade is the unlock's own, then the merged
        /// achievement data (native PlayStation, Exophase or the estimated grades).
        /// </summary>
        private string ResolveOfficialSanProfileKey(LocalSettings settings, Game game,
            AchievementUnlockNotificationItem context, RarityTier tier, string achievementName)
        {
            var key = OfficialSanProfileKey(context, tier);
            if (settings == null || !settings.OfficialSanTrophyMode || key == "completion" || key == "capstone")
            {
                return key;
            }

            var grade = (context?.Trophy ?? string.Empty).Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(grade))
            {
                grade = LookUpTrophyGrade(game, context?.ApiName, achievementName);
            }

            return TrophyProfileKey(grade, tier);
        }

        private static string TrophyProfileKey(string grade, RarityTier tier)
        {
            switch ((grade ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "bronze": return "bronze";
                case "silver": return "silver";
                case "gold": return "gold";
                case "platinum": return "capstone";
            }

            // No trophy metadata at all: the grade the estimator would give this rarity.
            switch (tier)
            {
                case RarityTier.UltraRare:
                case RarityTier.Rare: return "gold";
                case RarityTier.Uncommon: return "silver";
                default: return "bronze";
            }
        }

        /// <summary>
        /// The glow colour for a card whose theme follows rarity: always the achievement's rarity (never its
        /// trophy grade), taken from the rarity badge colours in the Display colour settings. A capstone can
        /// take the completion badge colours instead, and so does full completion.
        /// </summary>
        private (string first, string second) ResolveRarityGlowColors(LocalSettings settings, RarityTier tier, bool completion, bool capstone)
        {
            try
            {
                var persisted = _settings?.Persisted;
                if (completion || (capstone && settings.OfficialSanCapstoneGlowFromCompletion))
                {
                    // The completed-game badge is a two colour gradient; the glow uses both ends of it.
                    return (HexColor(RarityAppearanceHelper.GetCompletedStartColor(persisted)),
                            HexColor(RarityAppearanceHelper.GetCompletedEndColor(persisted)));
                }

                var hex = HexColor(RarityAppearanceHelper.GetBaseColor(tier, persisted));
                // The Ultra Rare badge used to default to the Platinum trophy's light blue; Ultra Rare is a sapphire.
                // Any colour chosen in the Display settings other than that old default is used as is.
                if (tier == RarityTier.UltraRare && string.Equals(hex, "#86C8FF", StringComparison.OrdinalIgnoreCase))
                {
                    hex = RarityColorSettings.DefaultUltraRare;
                }

                return (hex, string.Empty);
            }
            catch
            {
                return (string.Empty, string.Empty);
            }
        }

        private static string HexColor(System.Windows.Media.Color color)
        {
            return "#" + color.R.ToString("X2") + color.G.ToString("X2") + color.B.ToString("X2");
        }

        private JObject BuildGlowPayload(LocalSettings settings, RarityTier tier, bool completion, bool capstone)
        {
            var colors = ResolveRarityGlowColors(settings, tier, completion, capstone);
            // The rarity icon's own colour: always the achievement's rarity badge colour, whatever colour the glow takes.
            var badge = ResolveRarityGlowColors(settings, tier, false, false).first;
            return new JObject
            {
                ["badgeColor"] = badge,
                ["tier"] = completion ? "completion" : tier.ToString().ToLowerInvariant(),
                ["color"] = colors.first,
                // Only a completion-coloured glow has a second colour (the other end of the badge gradient).
                ["color2"] = colors.second,
                ["follow"] = settings.OfficialSanIconGlowFollowsRarity
            };
        }

        private static bool ThemeFileUsable(OfficialSanSlot slot)
        {
            return slot != null && !string.IsNullOrWhiteSpace(slot.ThemePath) && File.Exists(slot.ThemePath);
        }

        /// <summary>
        /// Picks the slot for one unlock: the profile's primary slot, or its second slot with a
        /// 50/50 chance when that is enabled. A profile without a usable theme uses the Default profile.
        /// </summary>
        private static OfficialSanSlot PickOfficialSanSlot(LocalSettings settings, string profileKey, bool? forceAlt, out bool usedAlt)
        {
            usedAlt = false;
            var profiles = settings.OfficialSanProfiles ?? new OfficialSanProfiles();
            var profile = profiles.Get(profileKey);

            var altUsable = ThemeFileUsable(profile.Alt) && (profile.AltEnabled || forceAlt == true);
            if (altUsable)
            {
                bool takeAlt;
                if (forceAlt.HasValue)
                {
                    takeAlt = forceAlt.Value;
                }
                else
                {
                    lock (SanRandom)
                    {
                        takeAlt = SanRandom.Next(2) == 1;
                    }
                }

                if (takeAlt)
                {
                    usedAlt = true;
                    return profile.Alt;
                }
            }

            if (ThemeFileUsable(profile.Primary))
            {
                return profile.Primary;
            }

            var fallback = profiles.Default;
            return ThemeFileUsable(fallback.Primary) ? fallback.Primary : null;
        }

        private void PlayOfficialSanSound(string path, int volumePercent)
        {
            if (string.IsNullOrWhiteSpace(path) || volumePercent <= 0)
            {
                return;
            }

            try
            {
                var resolved = ResolveSoundPath(path);
                if (!File.Exists(resolved))
                {
                    ForkLog.Wrap(_logger)?.Warn($"[OfficialSan] Sound file not found: {resolved}");
                    return;
                }

                var player = new System.Windows.Media.MediaPlayer();
                lock (ActiveSanPlayers)
                {
                    ActiveSanPlayers.Add(player);
                }

                void Done()
                {
                    try { player.Stop(); player.Close(); } catch { }
                    lock (ActiveSanPlayers)
                    {
                        ActiveSanPlayers.Remove(player);
                    }
                }

                player.MediaEnded += (_, __) => Done();
                player.MediaFailed += (_, __) => Done();
                player.Volume = Math.Max(0.0, Math.Min(1.0, volumePercent / 100.0));
                player.Open(new Uri(resolved));
                player.Play();

                var safety = new DispatcherTimer { Interval = TimeSpan.FromSeconds(45) };
                safety.Tick += (_, __) => { safety.Stop(); Done(); };
                safety.Start();
            }
            catch (Exception ex)
            {
                ForkLog.Wrap(_logger)?.Warn(ex, "[OfficialSan] Failed to play the notification sound.");
            }
        }

        private JObject BuildUpstreamElementsPayload(string providerKey, RarityTier tier, bool capstone)
        {
            try
            {
                var persisted = _settings?.Persisted;
                var toast = NotificationStyleResolver.Resolve(persisted, providerKey)?.Toast;
                if (toast == null)
                {
                    return null;
                }

                var color = RarityAppearanceHelper.GetBaseColor(tier, persisted);
                var colorText = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
                return new JObject
                {
                    ["showHeader"] = toast.ShowHeader,
                    ["showName"] = toast.ShowName,
                    ["showDescription"] = toast.ShowDescription,
                    ["showIcon"] = toast.ShowIcon,
                    ["showRarityPercent"] = toast.ShowRarityPercent,
                    ["headerScale"] = toast.HeaderFontSize.HasValue ? toast.HeaderFontSize.Value / 11.0 : 1.0,
                    ["titleScale"] = toast.TitleFontSize.HasValue ? toast.TitleFontSize.Value / 16.0 : 1.0,
                    ["bodyScale"] = toast.BodyFontSize.HasValue ? toast.BodyFontSize.Value / 11.0 : 1.0,
                    ["fontFamily"] = toast.FontFamily ?? string.Empty,
                    ["rarityColor"] = colorText,
                    ["rarityColoredName"] = toast.RarityColoredName,
                    ["glow"] = toast.ShowRarityGlow || toast.NotificationBorderGlow
                };
            }
            catch (Exception ex)
            {
                ForkLog.Wrap(_logger)?.Warn(ex, "[OfficialSan] Could not read the upstream element settings.");
                return null;
            }
        }

        /// <summary>
        /// Sends a test notification through the official SAN template for one profile (and,
        /// optionally, its second slot).
        /// </summary>
        private bool _hdrProbeNext;

        /// <summary>
        /// Shows the HDR probe (experimental): a test card in the same kind of window as a real notification that
        /// reports what the browser can do with HDR and draws patches that are only brighter than white when HDR
        /// output really works. Its report goes to the log and the clipboard.
        /// </summary>
        public bool ShowHdrProbe(LocalSettings settings, Game game)
        {
            _hdrProbeNext = true;
            var shown = false;
            try
            {
                shown = ShowOfficialSanTest(settings, "default", false, game?.Name ?? "HDR probe", "HDR probe", "HDR probe", null, game);
            }
            finally
            {
                _hdrProbeNext = false;
            }

            return shown;
        }

        public bool ShowOfficialSanTest(
            LocalSettings settings,
            string profileKey,
            bool useAlt,
            string gameName,
            string achievementName,
            string description,
            string iconPath,
            Game game)
        {
            var key = (profileKey ?? "common").Trim().ToLowerInvariant();
            var context = new AchievementUnlockNotificationItem(achievementName, iconPath, description, 25, null, null)
            {
                IsCapstone = key == "capstone",
                IsCompletion = key == "completion",
                // Sample category data, so a test card shows the Aether DLC tag and progress badge.
                CategoryLabel = "Sample DLC",
                CategoryKind = "DLC",
                CategoryUnlockedCount = 3,
                CategoryTotalCount = 10,
                UnlockedCount = 27,
                TotalCount = 40,
                RarityTier = key == "ultrarare" ? "UltraRare" : key == "rare" || key == "gold" ? "Rare" : key == "uncommon" || key == "silver" ? "Uncommon" : "Common",
                GlobalPercent = key == "ultrarare" ? 1.8 : key == "rare" || key == "gold" ? 9.5 : key == "uncommon" || key == "silver" ? 27.0 : key == "common" || key == "bronze" ? 64.0 : 3.0
            };
            RememberOfficialSanContext(gameName, context);
            return TryShowOfficialSanNotification(
                gameName,
                achievementName,
                iconPath,
                "Local",
                settings,
                game,
                description,
                null,
                null,
                key,
                useAlt);
        }

        /// <summary>
        /// The only unlock notification renderer: the official SAN template. It is deliberately
        /// independent of the plugin's notification switches, the per-provider toast flags and every
        /// legacy Santodan overlay setting.
        /// </summary>
        private void ShowOfficialSanUnlocks(
            string gameName,
            IReadOnlyList<AchievementUnlockNotificationItem> items,
            string providerKey,
            Game game,
            LocalSettings settings)
        {
            if (settings == null || !settings.UseOfficialSanTemplate || items == null)
            {
                return;
            }

            var safeGameName = string.IsNullOrWhiteSpace(gameName) ? "Current Game" : gameName.Trim();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                var name = item?.Name?.Trim();
                if (string.IsNullOrWhiteSpace(name) || !seen.Add(name))
                {
                    continue;
                }

                var current = item;
                RememberOfficialSanContext(safeGameName, current);
                var tier = RarityTier.Common;
                if (!string.IsNullOrWhiteSpace(current.RarityTier))
                {
                    RarityTierExtensions.TryParse(current.RarityTier, out tier);
                }

                // Registered now, before the card exists, so the toast pipeline (told of the unlock
                // right after this call) can bind its capture surface to it. Only when a screenshot
                // or clip is owed the card; otherwise nothing is ever recorded.
                var captureTap = current.RecordForCapture && game != null
                    ? SanCaptureTap.Create(game.Id, name, _logger, current.RecordForClip)
                    : null;

                // Remembered so the card can be replayed after the game closes, for a clip that has it
                // drawn on afterwards (Instant Replay mode).
                var replayRecipe = current.RecordForReplay && game != null
                    ? new SanReplayRecipe
                    {
                        GameName = safeGameName,
                        AchievementName = name,
                        IconPath = current.IconPath,
                        ProviderKey = providerKey,
                        Settings = settings,
                        Game = game,
                        Description = current.Description,
                        Rarity = current.Rarity,
                        Trophy = current.Trophy,
                        Item = current,
                    }
                    : null;

                var ticket = new SanNotificationScheduler.Ticket
                {
                    Game = safeGameName,
                    Label = name,
                    ProfileKey = ResolveOfficialSanProfileKey(settings, game, current, tier, name),
                    Kind = current.IsCompletion
                        ? SanNotificationScheduler.TicketKind.Completion
                        : current.IsCapstone
                            ? SanNotificationScheduler.TicketKind.Capstone
                            : SanNotificationScheduler.TicketKind.Normal,
                    Start = release =>
                    {
                        var shown = TryShowOfficialSanNotification(
                            safeGameName,
                            name,
                            current.IconPath,
                            providerKey,
                            settings,
                            game,
                            current.Description,
                            current.Rarity,
                            current.Trophy,
                            onSlotReleased: release,
                            captureTap: captureTap,
                            recipe: replayRecipe);
                        if (!shown)
                        {
                            captureTap?.MarkFailed();
                        }
                        else if (replayRecipe != null)
                        {
                            SanReplayRegistry.Add(game.Id, name, replayRecipe);
                        }

                        return shown;
                    }
                };

                RunOnUiThread(() =>
                {
                    try
                    {
                        SanScheduler.Enqueue(
                            ticket,
                            ReadSanStackPolicy,
                            message => ForkLog.Wrap(_logger)?.Info("[OfficialSan] " + message));
                    }
                    catch (Exception ex)
                    {
                        ForkLog.Wrap(_logger)?.Warn(ex, "[OfficialSan] Failed to show an unlock notification.");
                    }
                });
            }
        }

        /// <summary>The SAN presets that show Bronze / Silver / Gold trophies (the PlayStation ones).</summary>
        /// <summary>
        /// The preset a "tbhb-" variant is built on. The TBHB versions of Default, Epic, PS5 and Xbox ship as
        /// separate presets so the originals keep working, and get the same handling as the originals.
        /// </summary>
        internal static string BasePresetKey(string preset)
        {
            var key = (preset ?? string.Empty).Trim().ToLowerInvariant();
            return key.StartsWith("tbhb-", StringComparison.Ordinal) ? key.Substring(5) : key;
        }

        private static bool IsPlayStationPreset(string preset)
        {
            var key = BasePresetKey(preset);
            return key == "ps5" || key == "ps4" || key == "ps3";
        }

        private static string ToSanTier(RarityTier tier, bool capstone, double percent = double.NaN)
        {
            if (capstone)
            {
                return "psnplatinum";
            }

            switch (tier)
            {
                case RarityTier.UltraRare: return !double.IsNaN(percent) && percent <= 1.0 ? "diamond" : "sapphire";
                case RarityTier.Rare: return "gold";
                case RarityTier.Uncommon: return "silver";
                default: return "bronze";
            }
        }

        private static bool IsUsableImage(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            return path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                   path.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                   File.Exists(path);
        }

        /// <summary>The decoration slot a Bronze / Silver / Gold grade lives in (bronze, silver, gold).</summary>
        private static int PlayStationGradeSlot(string grade)
        {
            return grade == "gold" ? 2 : grade == "silver" ? 1 : 0;
        }

        /// <summary>Reads one entry of a PlayStation preset's decoration icons; empty when missing or not a usable image.</summary>
        private static string ReadDecorationSlot(OfficialSanTheme theme, int index)
        {
            var presetIcons = (theme?.Customisation?["customicons"] as JObject)?[theme.Preset] as JObject;
            var current = presetIcons?["decoration"];
            string value = null;
            if (current is JArray array)
            {
                if (index >= 0 && index < array.Count)
                {
                    value = array[index]?.Value<string>();
                }
            }
            else if (current != null && current.Type == JTokenType.String)
            {
                value = current.Value<string>();
            }

            return IsUsableImage(value) ? value : string.Empty;
        }

        /// <summary>
        /// The trophy art for a Bronze / Silver / Gold grade on a PlayStation layout: the Display-settings
        /// trophy image when custom icons are on, otherwise the art the user's own theme for that grade
        /// carries (the Common / Uncommon / Rare profile's theme). Empty keeps the layout's own icon.
        /// Only supplies art; it never changes which layout or rarity tier the card uses.
        /// </summary>
        private string ResolvePlayStationGradeArt(LocalSettings settings, string grade, OfficialSanTheme currentTheme,
            string currentProfileKey, string forcedProfileKey, bool? forcedAlt, string runtimeRoot, out string source)
        {
            source = string.Empty;
            var overrides = _settings?.Persisted?.RarityIconOverrides;
            if (settings.OfficialSanUseCustomRarityIcons && overrides != null)
            {
                var custom = grade == "gold" ? overrides.TrophyGold : grade == "silver" ? overrides.TrophySilver : overrides.TrophyBronze;
                if (IsUsableImage(custom))
                {
                    source = "the Display settings";
                    return custom;
                }
            }

            var index = PlayStationGradeSlot(grade);
            var gradeProfileKey = settings.OfficialSanTrophyMode
                ? grade
                : grade == "gold" ? "rare" : grade == "silver" ? "uncommon" : "common";
            if (string.Equals(gradeProfileKey, currentProfileKey, StringComparison.OrdinalIgnoreCase) || forcedProfileKey != null)
            {
                var own = ReadDecorationSlot(currentTheme, index);
                if (!string.IsNullOrEmpty(own))
                {
                    source = "this layout's own theme";
                }

                return own;
            }

            var gradeSlot = PickOfficialSanSlot(settings, gradeProfileKey, forcedAlt, out _);
            if (gradeSlot == null || !ThemeFileUsable(gradeSlot))
            {
                return string.Empty;
            }

            var gradeTheme = OfficialSanThemeService.Load(gradeSlot.ThemePath, runtimeRoot, OfficialSanCacheRoot());
            if (!IsPlayStationPreset(gradeTheme?.Preset))
            {
                return string.Empty;
            }

            var art = ReadDecorationSlot(gradeTheme, index);
            if (!string.IsNullOrEmpty(art))
            {
                source = "the " + gradeProfileKey + " profile's theme";
            }

            return art;
        }

        /// <summary>
        /// Puts one trophy image into every rarity-tier decoration slot (bronze, silver, gold, sapphire,
        /// diamond; the platinum slot is left alone) so whichever slot SAN picks for the card's rarity tier
        /// shows the achievement's own trophy. The tier itself is unchanged, so the glow still follows rarity.
        /// </summary>
        private static void SetPlayStationTrophySlots(OfficialSanTheme theme, string art)
        {
            var presetIcons = (theme?.Customisation?["customicons"] as JObject)?[theme.Preset] as JObject;
            if (presetIcons == null)
            {
                return;
            }

            var slots = new string[6];
            var current = presetIcons["decoration"];
            if (current is JArray array)
            {
                for (var i = 0; i < slots.Length && i < array.Count; i++)
                {
                    slots[i] = array[i]?.Value<string>();
                }
            }
            else if (current != null && current.Type == JTokenType.String)
            {
                for (var i = 0; i < slots.Length; i++)
                {
                    slots[i] = current.Value<string>();
                }
            }

            foreach (var i in new[] { 0, 1, 2, 3, 5 })
            {
                slots[i] = art;
            }

            presetIcons["decoration"] = new JArray(slots.Cast<object>());
        }

        /// <summary>
        /// Writes Playnite Achievements' custom rarity / trophy images (Display settings) into the
        /// theme's per-tier icon slots, so the theme keeps its layout but shows the user's artwork.
        /// Slots without a custom image keep the theme's own icon.
        /// </summary>
        private void ApplyCustomRarityIconsToTheme(OfficialSanTheme theme, bool completion)
        {
            var overrides = _settings?.Persisted?.RarityIconOverrides;
            if (overrides == null)
            {
                return;
            }

            var customisation = theme.Customisation;
            var preset = theme.Preset;
            var icons = customisation["customicons"] as JObject;
            var presetIcons = icons?[preset] as JObject;
            if (presetIcons == null)
            {
                return;
            }

            // Tier order used by SAN presets: bronze, silver, gold, sapphire, PSN platinum, diamond.
            var slots = new string[6];
            var current = presetIcons["decoration"];
            if (current is JArray array)
            {
                for (var i = 0; i < slots.Length && i < array.Count; i++)
                {
                    slots[i] = array[i]?.Value<string>();
                }
            }
            else if (current != null && current.Type == JTokenType.String)
            {
                for (var i = 0; i < slots.Length; i++)
                {
                    slots[i] = current.Value<string>();
                }
            }

            var changed = false;
            void Set(int index, string path, string badgeKey)
            {
                if (!IsUsableImage(path))
                {
                    return;
                }

                slots[index] = path;
                changed = true;
                if (!string.IsNullOrEmpty(badgeKey))
                {
                    customisation[badgeKey] = path;
                }
            }

            Set(0, overrides.Common, "percentbadgeimgbronze");
            Set(1, overrides.Uncommon, "percentbadgeimgsilver");
            Set(2, overrides.Rare, "percentbadgeimggold");
            Set(3, overrides.UltraRare, "percentbadgeimgsapphire");
            var capstoneImage = IsUsableImage(overrides.CapstonePlatinum) ? overrides.CapstonePlatinum : overrides.TrophyPlatinum;
            Set(4, capstoneImage, "percentbadgeimgplatinum");
            if (completion && IsUsableImage(overrides.TrophyPlatinum))
            {
                presetIcons["plat"] = overrides.TrophyPlatinum;
                changed = true;
            }

            if (!changed)
            {
                return;
            }

            // Slots left empty fall back to the nearest filled lower tier, as SAN does.
            for (var i = 0; i < slots.Length; i++)
            {
                if (string.IsNullOrEmpty(slots[i]))
                {
                    slots[i] = i > 0 ? slots[i - 1] : string.Empty;
                }
            }

            presetIcons["decoration"] = new JArray(slots.Cast<object>());
        }

        /// <summary>
        /// Game backgrounds are often multi-megabyte 4K images. Decoding one inside the notification
        /// page takes about a second, which is the delay between the unlock and the card appearing.
        /// A 1280 px copy (cached on disk) decodes in a few milliseconds and looks the same at
        /// notification size.
        /// </summary>
        private static string DownscaleForNotification(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath))
            {
                return fullPath;
            }

            try
            {
                var info = new FileInfo(fullPath);
                if (!info.Exists || info.Length < 300 * 1024)
                {
                    return fullPath;
                }

                var directory = Path.Combine(Path.GetTempPath(), "PlayniteAchievements", "san-img");
                Directory.CreateDirectory(directory);
                string key;
                using (var md5 = System.Security.Cryptography.MD5.Create())
                {
                    key = BitConverter.ToString(md5.ComputeHash(Encoding.UTF8.GetBytes(
                        fullPath + "|" + info.Length + "|" + info.LastWriteTimeUtc.Ticks))).Replace("-", string.Empty);
                }

                var target = Path.Combine(directory, key + ".jpg");
                if (File.Exists(target))
                {
                    return target;
                }

                var bitmap = new System.Windows.Media.Imaging.BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                bitmap.DecodePixelWidth = 1280;
                bitmap.UriSource = new Uri(fullPath);
                bitmap.EndInit();
                bitmap.Freeze();
                var encoder = new System.Windows.Media.Imaging.JpegBitmapEncoder { QualityLevel = 88 };
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                var temp = target + ".tmp";
                using (var stream = File.Create(temp))
                {
                    encoder.Save(stream);
                }

                File.Move(temp, target);
                return target;
            }
            catch
            {
                return fullPath;
            }
        }

        private string ResolveGameImagePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            try
            {
                var full = _api?.Database?.GetFullFilePath(path);
                return !string.IsNullOrWhiteSpace(full) && File.Exists(full) ? full : string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static double ParsePercent(string rarityText)
        {
            if (string.IsNullOrWhiteSpace(rarityText))
            {
                return double.NaN;
            }

            var match = Regex.Match(rarityText, "(\\d+(?:[.,]\\d+)?)\\s*%");
            if (!match.Success)
            {
                return double.NaN;
            }

            return double.TryParse(match.Groups[1].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                ? value
                : double.NaN;
        }

        /// <summary>
        /// The community presets that were written against the TBHB core (Aether, Notch, Prism and the "tbhb-"
        /// builds of Default, Epic, PS5 and Xbox). They get PA's trophy, the Playnite game icon as the game
        /// logo, and the background-art option.
        /// </summary>
        private static bool IsTbhbStyleTheme(OfficialSanTheme theme)
        {
            var key = (theme?.Preset ?? string.Empty).Trim().ToLowerInvariant();
            return key == "aether" || key == "notch" || key == "prism" || key.StartsWith("tbhb-", StringComparison.Ordinal);
        }

        /// <summary>The Aether preset (the TBHB SAN 2.0 theme).</summary>
        private static bool IsAetherTheme(OfficialSanTheme theme)
        {
            return theme != null && string.Equals(theme.Preset, "aether", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// The game's Steam library hero from the local Steam install, the same file SAN's own game art
        /// reads (appcache/librarycache). Nothing is downloaded. Empty when Steam is not installed or the
        /// game's art has not been cached.
        /// </summary>
        private static string FindSteamLibraryHero(int appId)
        {
            if (appId <= 0)
            {
                return string.Empty;
            }

            var steamPath = PlayniteAchievements.Providers.Steam.Local.SteamInstallLocator.ResolveSteamPath(null);
            if (string.IsNullOrWhiteSpace(steamPath))
            {
                return string.Empty;
            }

            var cache = Path.Combine(steamPath, "appcache", "librarycache");
            if (!Directory.Exists(cache))
            {
                return string.Empty;
            }

            var id = appId.ToString(CultureInfo.InvariantCulture);
            foreach (var ext in new[] { "jpg", "png" })
            {
                var legacy = Path.Combine(cache, id + "_library_hero." + ext);
                if (File.Exists(legacy))
                {
                    return legacy;
                }
            }

            var folder = Path.Combine(cache, id);
            if (Directory.Exists(folder))
            {
                foreach (var file in Directory.EnumerateFiles(folder, "library_hero.*", SearchOption.AllDirectories))
                {
                    var ext = Path.GetExtension(file);
                    if (string.Equals(ext, ".jpg", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(ext, ".png", StringComparison.OrdinalIgnoreCase))
                    {
                        return file;
                    }
                }
            }

            return string.Empty;
        }

        /// <summary>
        /// The game's logo from the local Steam install, the file SAN's own game art uses: a custom logo from a
        /// Steam user's grid folder first, then appcache/librarycache. Nothing is downloaded. Empty when Steam is not
        /// installed or the game's logo has not been cached.
        /// </summary>
        private static string FindSteamLibraryLogo(int appId)
        {
            if (appId <= 0)
            {
                return string.Empty;
            }

            var steamPath = PlayniteAchievements.Providers.Steam.Local.SteamInstallLocator.ResolveSteamPath(null);
            if (string.IsNullOrWhiteSpace(steamPath))
            {
                return string.Empty;
            }

            var id = appId.ToString(CultureInfo.InvariantCulture);
            var extensions = new[] { "png", "jpg", "jpeg", "webp" };

            var userdata = Path.Combine(steamPath, "userdata");
            if (Directory.Exists(userdata))
            {
                foreach (var user in Directory.EnumerateDirectories(userdata))
                {
                    var grid = Path.Combine(user, "config", "grid");
                    foreach (var ext in extensions)
                    {
                        var custom = Path.Combine(grid, id + "_logo." + ext);
                        if (File.Exists(custom))
                        {
                            return custom;
                        }
                    }
                }
            }

            var cache = Path.Combine(steamPath, "appcache", "librarycache");
            if (!Directory.Exists(cache))
            {
                return string.Empty;
            }

            var folder = Path.Combine(cache, id);
            if (Directory.Exists(folder))
            {
                foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
                {
                    var name = Path.GetFileNameWithoutExtension(file);
                    var ext = Path.GetExtension(file).TrimStart('.').ToLowerInvariant();
                    if (extensions.Contains(ext) &&
                        (string.Equals(name, "logo", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(name, id + "_logo", StringComparison.OrdinalIgnoreCase)))
                    {
                        return file;
                    }
                }
            }

            foreach (var ext in extensions)
            {
                var flat = Path.Combine(cache, id + "_logo." + ext);
                if (File.Exists(flat))
                {
                    return flat;
                }
            }

            return string.Empty;
        }

        /// <summary>The game logo a community theme shows: the Playnite icon, or the Steam library logo when chosen and present.</summary>
        private string ResolveTbhbLogo(LocalSettings settings, Game game, string playniteIcon)
        {
            if (settings.OfficialSanAetherLogoSource != OfficialSanAetherLogo.SteamLogo)
            {
                return playniteIcon;
            }

            try
            {
                if (PlayniteAchievements.Providers.Steam.SteamGameIdentity.TryGetSteamAppId(game, out var appId))
                {
                    var logo = FindSteamLibraryLogo(appId);
                    if (!string.IsNullOrEmpty(logo))
                    {
                        return logo;
                    }

                    ForkLog.Wrap(_logger)?.Info("[OfficialSan] No Steam library logo cached for app " + appId + "; using the Playnite icon.");
                }
            }
            catch (Exception ex)
            {
                ForkLog.Wrap(_logger)?.Warn("[OfficialSan] Reading the Steam library logo failed (" + ex.Message + "); using the Playnite icon.");
            }

            return playniteIcon;
        }

        /// <summary>
        /// Aether's background art: the game's Steam library hero by default (the theme's original source,
        /// read from the local Steam install), or the Playnite background when that option is chosen or the
        /// game has no Steam art. <paramref name="playniteHeader"/> is the Playnite background already resolved.
        /// </summary>
        private string ResolveAetherHeader(OfficialSanAetherBackground source, Game game, string playniteHeader)
        {
            if (source != OfficialSanAetherBackground.Steam)
            {
                return playniteHeader;
            }

            try
            {
                if (PlayniteAchievements.Providers.Steam.SteamGameIdentity.TryGetSteamAppId(game, out var appId))
                {
                    var hero = FindSteamLibraryHero(appId);
                    if (!string.IsNullOrEmpty(hero))
                    {
                        return DownscaleForNotification(hero);
                    }

                    ForkLog.Wrap(_logger)?.Info("[OfficialSan] Aether: no Steam library hero cached for app " + appId + "; using the Playnite background.");
                }
            }
            catch (Exception ex)
            {
                ForkLog.Wrap(_logger)?.Warn("[OfficialSan] Aether: reading the Steam library hero failed (" + ex.Message + "); using the Playnite background.");
            }

            return playniteHeader;
        }

        /// <summary>The XB Modern preset with an animated emblem set as the theme's logo.</summary>
        private static bool IsXboxEmblemTheme(OfficialSanTheme theme)
        {
            if (theme == null || BasePresetKey(theme.Preset) != "xboxone")
            {
                return false;
            }

            var icons = theme.Customisation?["customicons"] as JObject;
            var xbox = icons?["xboxone"] as JObject;
            var logo = xbox?["logo"];
            return logo != null && logo.Type == JTokenType.String && !string.IsNullOrWhiteSpace((string)logo) &&
                   theme.Customisation["usegameicon"]?.Value<bool>() != true;
        }

        /// <summary>
        /// The achievement's Bronze / Silver / Gold / Platinum grade from the merged achievement data (what the
        /// achievement lists show: the platform's own grade, an Exophase PlayStation source's, a user's), or empty.
        /// </summary>
        private string LookUpTrophyGrade(Game game, string apiName, string displayName)
        {
            try
            {
                var reads = (PlayniteAchievementsPlugin.Instance?.CacheManager as PlayniteAchievements.Services.Cache.ICacheReadOptimizations)?.Reads;
                if (reads == null || game == null)
                {
                    return string.Empty;
                }

                var query = PlayniteAchievements.Services.Database.AchievementQuery.CurrentUser;
                var rows = !string.IsNullOrWhiteSpace(apiName)
                    ? reads.Rows(query.ForAchievements(new[] { new KeyValuePair<Guid, string>(game.Id, apiName) }))
                    : reads.Rows(query.ForGames(new[] { game.Id }));
                var row = rows?.FirstOrDefault(r => r != null &&
                    (!string.IsNullOrWhiteSpace(apiName) ||
                     string.Equals(r.DisplayName?.Trim(), displayName?.Trim(), StringComparison.OrdinalIgnoreCase)));
                return (row?.TrophyType ?? string.Empty).Trim().ToLowerInvariant();
            }
            catch (Exception ex)
            {
                ForkLog.Wrap(_logger)?.Warn("[OfficialSan] Could not read the achievement's trophy grade: " + ex.Message);
                return string.Empty;
            }
        }

        /// <summary>A grade for a test card of the given tier, so the PlayStation trophy style can be seen in a preview.</summary>
        private static string SampleTrophyGrade(string profileKey)
        {
            switch ((profileKey ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "capstone": return "platinum";
                case "gold":
                case "ultrarare": return "gold";
                case "silver": return "silver";
                case "rare": return "gold";
                case "uncommon": return "silver";
                default: return "bronze";
            }
        }

        /// <summary>
        /// PA's trophy for the inline icon. Full completion shows the Completed badge and a capstone the
        /// Capstone Platinum trophy. Otherwise the PlayStation style uses the achievement's Bronze /
        /// Silver / Gold / Platinum trophy metadata (the rarity badge when it has none), and the
        /// Rarity style uses the badge for the rarity tier.
        /// </summary>
        private static ImageSource PickPaTrophy(PersistedSettings persisted, OfficialSanXboxTrophyStyle style,
            RarityTier tier, string trophy, bool completion, bool capstone)
        {
            if (persisted == null)
            {
                return null;
            }

            try
            {
                if (completion)
                {
                    return RarityAppearanceHelper.CreateCompletedBadgePreview(persisted, true);
                }

                if (capstone)
                {
                    return RarityAppearanceHelper.CreateCapstonePlatinumPreview(persisted);
                }

                if (style == OfficialSanXboxTrophyStyle.PlayStation)
                {
                    string key = null;
                    switch ((trophy ?? string.Empty).Trim().ToLowerInvariant())
                    {
                        case "bronze": key = "TrophyBronze"; break;
                        case "silver": key = "TrophySilver"; break;
                        case "gold": key = "TrophyGold"; break;
                        case "platinum": key = "TrophyPlatinum"; break;
                    }

                    if (key != null)
                    {
                        return RarityAppearanceHelper.CreateTrophyPreview(key, persisted, true);
                    }
                }

                return RarityAppearanceHelper.CreateBadgePreview(tier, persisted, true);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Draws an image (fitted, centered) onto a 128 px transparent PNG in the SAN cache and returns its path.</summary>
        private string RenderPaTrophyPath(ImageSource source, int size = 128)
        {
            if (source == null)
            {
                return string.Empty;
            }

            try
            {
                var width = source.Width > 0 ? source.Width : size;
                var height = source.Height > 0 ? source.Height : size;
                var fit = Math.Min(size / width, size / height);
                var drawWidth = width * fit;
                var drawHeight = height * fit;

                var visual = new DrawingVisual();
                using (var dc = visual.RenderOpen())
                {
                    dc.DrawImage(source, new Rect((size - drawWidth) / 2, (size - drawHeight) / 2, drawWidth, drawHeight));
                }

                var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(visual);
                bitmap.Freeze();

                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                byte[] bytes;
                using (var stream = new MemoryStream())
                {
                    encoder.Save(stream);
                    bytes = stream.ToArray();
                }

                string hash;
                using (var sha = SHA1.Create())
                {
                    hash = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", string.Empty).Substring(0, 16).ToLowerInvariant();
                }

                var dir = Path.Combine(OfficialSanCacheRoot(), "pa-trophies");
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, hash + ".png");
                if (!File.Exists(path))
                {
                    File.WriteAllBytes(path, bytes);
                }

                return path;
            }
            catch (Exception ex)
            {
                ForkLog.Wrap(_logger)?.Warn("[OfficialSan] Could not render the PA trophy for the notification: " + ex.Message);
                return string.Empty;
            }
        }

        /// <summary>A per-profile Xbox-style flag: the tier's own value, else the Default tab's, else the global setting.</summary>
        private static bool XboxFlag(OfficialSanProfiles profiles, string profileKey, Func<OfficialSanProfile, OfficialSanXboxToggle> get, bool fallback)
        {
            var value = get(profiles.Get(profileKey));
            if (value == OfficialSanXboxToggle.Default)
            {
                value = get(profiles.Default);
            }

            return value == OfficialSanXboxToggle.On ? true : value == OfficialSanXboxToggle.Off ? false : fallback;
        }

        /// <summary>A per-profile Xbox-style choice: the tier's own value, else the Default tab's (Default = use the global setting).</summary>
        private static T XboxPick<T>(OfficialSanProfiles profiles, string profileKey, Func<OfficialSanProfile, T> get) where T : struct
        {
            var value = get(profiles.Get(profileKey));
            return EqualityComparer<T>.Default.Equals(value, default(T)) ? get(profiles.Default) : value;
        }

        /// <summary>The global laurel mode as the on/off value a tier would get (also what the style editor shows as the default).</summary>
        internal static bool XboxLaurelDefault(OfficialSanXboxLaurelMode mode, bool completion, bool capstone, RarityTier tier)
        {
            return mode == OfficialSanXboxLaurelMode.Always ||
                   (mode == OfficialSanXboxLaurelMode.RareAndMythic && (completion || capstone || tier >= RarityTier.Rare));
        }

        /// <summary>
        /// The global Xbox-style values as the style editor's "unticked" defaults for one profile, so a row
        /// shows what the notification will really do when the row is not overridden.
        /// </summary>
        internal static void AddXboxBaseline(JObject baseline, LocalSettings settings, string profileKey)
        {
            if (baseline == null || settings == null)
            {
                return;
            }

            var key = (profileKey ?? string.Empty).Trim().ToLowerInvariant();
            var rareUp = key == "rare" || key == "gold" || key == "ultrarare" || key == "capstone" || key == "completion";
            baseline["paXboxTrophy"] = settings.OfficialSanXboxInlineTrophy;
            baseline["paXboxTrophyStyle"] = settings.OfficialSanXboxTrophyStyle == OfficialSanXboxTrophyStyle.PlayStation ? "playstation" : "rarity";
            baseline["paXboxLaurel"] = settings.OfficialSanXboxLaurel == OfficialSanXboxLaurelMode.Always ||
                                       (settings.OfficialSanXboxLaurel == OfficialSanXboxLaurelMode.RareAndMythic && rareUp);
            baseline["paXboxTint"] = settings.OfficialSanXboxTintEmblem;
            baseline["paXboxKeepPercent"] = settings.OfficialSanXboxKeepThemePercent;
            baseline["paXboxScore"] = settings.OfficialSanXboxScoreFallback == OfficialSanScoreFallback.Prestige ? "prestige"
                : settings.OfficialSanXboxScoreFallback == OfficialSanScoreFallback.None ? "none" : "collection";
        }

        private static bool IsMythicTheme(OfficialSanTheme theme)
        {
            var dir = string.IsNullOrWhiteSpace(theme?.CacheDir) ? string.Empty : Path.GetFileName(theme.CacheDir.TrimEnd('\\', '/'));
            return Regex.IsMatch((theme?.Label ?? string.Empty) + " " + dir, "mythic", RegexOptions.IgnoreCase);
        }

        private bool TryShowOfficialSanNotification(
            string gameName,
            string achievementName,
            string achievementIconPath,
            string providerKey,
            LocalSettings settings,
            Game game,
            string achievementDescription,
            string achievementRarity,
            string achievementTrophy,
            string forcedProfileKey = null,
            bool? forcedAlt = null,
            Action onSlotReleased = null,
            SanCaptureTap captureTap = null,
            SanReplayRecipe recipe = null)
        {
            // A replay re-shows an unlock's card (after the game closed) in a hidden window that is
            // stepped through its animation instead of played, and never plays sound or takes a slot.
            var replaying = recipe != null && recipe.Replaying;
            if (replaying && recipe.UsedAlt.HasValue)
            {
                forcedAlt = recipe.UsedAlt;
            }

            // Everything before the card's own stopwatch starts: choosing the theme, the PA data, the payload and
            // the window. It is logged with the on-screen time so a slow preparation is visible.
            var prepWatch = System.Diagnostics.Stopwatch.StartNew();
            if (settings == null || !settings.UseOfficialSanTemplate)
            {
                return false;
            }

            try
            {
                var runtimeRoot = OfficialSanThemeService.FindRuntimeRoot(GetPluginAssemblyDirectory());
                if (string.IsNullOrWhiteSpace(runtimeRoot))
                {
                    ForkLog.Wrap(_logger)?.Warn("[OfficialSan] The bundled SAN runtime was not found; using the regular renderer.");
                    return false;
                }

                var context = TakeOfficialSanContext(gameName, achievementName);
                var tier = RarityTier.Common;
                if (context != null && !string.IsNullOrWhiteSpace(context.RarityTier))
                {
                    RarityTierExtensions.TryParse(context.RarityTier, out tier);
                }

                var capstone = context?.IsCapstone == true;
                var completion = context?.IsCompletion == true;
                var profileKey = string.IsNullOrWhiteSpace(forcedProfileKey)
                    ? ResolveOfficialSanProfileKey(settings, game, context, tier, achievementName)
                    : forcedProfileKey;
                var slot = PickOfficialSanSlot(settings, profileKey, forcedAlt, out var usedAlt);
                if (slot == null)
                {
                    ForkLog.Wrap(_logger)?.Warn($"[OfficialSan] No .san theme is set for '{profileKey}' (or the Default profile); using the regular renderer.");
                    return false;
                }

                var themePath = slot.ThemePath;
                if (recipe != null && !replaying)
                {
                    // Which of the two themes the live card used, so its replay picks the same one.
                    recipe.UsedAlt = usedAlt;
                }

                var theme = OfficialSanThemeService.Load(themePath, runtimeRoot, OfficialSanCacheRoot());

                // PlayStation layouts (PS5 / PS4 / PS3 presets) show the achievement's own Bronze / Silver / Gold
                // trophy rather than one picked from its rarity. Only the trophy ART follows the grade: the
                // profile, the layout, the rarity tier and everything drawn from it (the glow and borders)
                // keep following the achievement's rarity, so a Bronze trophy that is Rare by rarity still
                // gets the Rare layout and glow. The grade the unlock carried is used first, then the
                // merged achievement data (an Exophase PlayStation source's grades and the estimated grades
                // included). Capstones, completions and Platinum grades are left alone, so they keep the
                // layout's own Platinum art (a GIF in the capstone layouts).
                var psGrade = string.Empty;
                var psGradeArt = string.Empty;
                if (IsPlayStationPreset(theme?.Preset) && !completion && !capstone)
                {
                    psGrade = (achievementTrophy ?? string.Empty).Trim().ToLowerInvariant();
                    var psGradeSource = "unlock";
                    if (string.IsNullOrEmpty(psGrade) && forcedProfileKey == null)
                    {
                        psGrade = LookUpTrophyGrade(game, context?.ApiName, achievementName);
                        psGradeSource = "achievement data";
                    }
                    else if (string.IsNullOrEmpty(psGrade) && forcedProfileKey != null)
                    {
                        psGrade = SampleTrophyGrade(forcedProfileKey);
                        psGradeSource = "test sample";
                    }

                    if (psGrade != "bronze" && psGrade != "silver" && psGrade != "gold")
                    {
                        ForkLog.Wrap(_logger)?.Info(string.IsNullOrEmpty(psGrade)
                            ? "[OfficialSan] PlayStation layout: '" + achievementName + "' has no trophy grade; using its rarity tier."
                            : "[OfficialSan] PlayStation layout: '" + achievementName + "' is " + psGrade + "; leaving the layout as chosen.");
                        psGrade = string.Empty;
                    }
                    else
                    {
                        psGradeArt = ResolvePlayStationGradeArt(settings, psGrade, theme, profileKey,
                            forcedProfileKey, forcedAlt, runtimeRoot, out var artSource);
                        ForkLog.Wrap(_logger)?.Info("[OfficialSan] PlayStation layout: '" + achievementName + "' is " + psGrade +
                                                    " (from the " + psGradeSource + "); the layout and glow stay on its rarity" +
                                                    (string.IsNullOrEmpty(psGradeArt) ? "; the theme keeps its own trophy art." : "; trophy art from " + artSource + "."));
                    }
                }

                if (settings.OfficialSanUseCustomRarityIcons)
                {
                    ApplyCustomRarityIconsToTheme(theme, completion);
                }

                if (!string.IsNullOrEmpty(psGradeArt))
                {
                    SetPlayStationTrophySlots(theme, psGradeArt);
                }

                // The HDR probe needs more room than a card and stays up for a while.
                var hdrProbe = _hdrProbeNext;
                _hdrProbeNext = false;
                if (hdrProbe)
                {
                    theme.BaseWidth = 640;
                    theme.BaseHeight = 340;
                }

                // Each slot (the primary theme and the 50/50 second one) can have its own size; 0 follows the general scale.
                var scalePercent = slot.ScalePercent > 0 ? slot.ScalePercent : settings.OfficialSanScalePercent;
                var scale = theme.ThemeScale * (scalePercent / 100.0);
                theme.Customisation["scale"] = scale * 100.0;

                var displaySeconds = slot.DurationSeconds > 0
                    ? slot.DurationSeconds
                    : theme.ThemeDisplayTimeSeconds;

                // SAN themes time their own animations from the theme's display time (the Xbox presets
                // hold, swap and close on it), so the chosen duration has to go into the theme itself.
                if (hdrProbe)
                {
                    displaySeconds = 45;
                }

                theme.Customisation["displaytime"] = displaySeconds;

                // The profile's own style settings win over the theme's values. Scale, display time
                // and position are not in the catalog: the plugin has its own settings for those.
                var paStyle = ApplySanStyleOverrides(theme.Customisation, slot);

                // Xbox-style themes (XB Modern preset with an animated emblem in the logo slot) keep that
                // emblem for good; the real achievement icon gets its own square on the right.
                var xboxEmblem = IsXboxEmblemTheme(theme);
                var xboxRightIcon = xboxEmblem && !completion && !IsMythicTheme(theme) &&
                                    IsUsableImage(achievementIconPath);
                // SAN sizes every font from the window width (3% of its longest side), so the font is
                // pinned to the window the theme was designed for, not to the widened one below.
                var xboxFontRefLongest = (theme.BaseWidth + theme.Offset * 2) * scale;
                if (xboxEmblem)
                {
                    // The icon square sits beside the text, so widen the card (and with it the window)
                    // by its width plus margin; the text area stays as wide as the theme designed it.
                    // The circle mirrors the emblem circle on the left, so it is as wide as the card is tall.
                    var rightIconUnits = xboxRightIcon ? Math.Max(0, theme.BaseHeight) + 10 : 0;

                    // The card is as wide as the theme says, so long text would be cut off. Estimate the
                    // width the text needs (about 0.62 em per character; the description wraps to two
                    // lines) and make the window that wide, up to double the designed width. The host page then
                    // fits the card to the real text, so a short text gets a short card inside it.
                    var fontPx = 0.03 * xboxFontRefLongest + 0.8;
                    var textColumnUnits = theme.BaseWidth - theme.BaseHeight - 20;
                    // "Ultra-Rare Achievement unlocked" is the longest text this can become ("Trophy earned" is shorter).
                    var unlockLen = 32;

                    var chars = Math.Max(
                        Math.Max(unlockLen + 10, (achievementName ?? string.Empty).Length + 9),
                        Math.Ceiling((achievementDescription ?? string.Empty).Length / 2.0));
                    var neededUnits = chars * 0.62 * fontPx / scale;
                    var growUnits = Math.Max(0, Math.Min(neededUnits - textColumnUnits, theme.BaseWidth * 1.0));
                    theme.BaseWidth += rightIconUnits + Math.Ceiling(growUnits);
                }

                var position = slot.UseThemePosition
                    ? SanToPosition(OfficialSanThemeService.PositionName(theme.Customisation))
                    : slot.Position;

                var percent = context?.GlobalPercent ?? ParsePercent(achievementRarity);
                var hasPercent = !double.IsNaN(percent) && percent >= 0;
                var iconPath = IsUsableImage(achievementIconPath) ? achievementIconPath : string.Empty;
                var gameIcon = ResolveGameImagePath(context?.GameIconPath ?? game?.Icon);
                var header = DownscaleForNotification(ResolveGameImagePath(context?.GameCoverPath ?? game?.BackgroundImage ?? game?.CoverImage));
                var aether = IsAetherTheme(theme);
                var tbhbStyle = IsTbhbStyleTheme(theme);
                if (tbhbStyle)
                {
                    header = ResolveAetherHeader(settings.OfficialSanAetherBackgroundSource, game, header);
                }

                bool? showPercent = null;
                if (settings.OfficialSanPercentMode == OfficialSanPercentMode.Always) showPercent = true;
                if (settings.OfficialSanPercentMode == OfficialSanPercentMode.Never) showPercent = false;

                var trophy = (achievementTrophy ?? string.Empty).Trim().ToLowerInvariant();
                // The rarity pill (under the achievement icon) is drawn by the host page. It is never
                // shown for the 100% completion unlock, and "Never show" hides every percentage.
                // Every Xbox-style option can be set per profile (Edit style); the global setting is the default.
                // Xbox-style options are per profile (the tier), then the Default tab, then the settings page.
                var xbProfiles = settings.OfficialSanProfiles ?? new OfficialSanProfiles();
                var xboxKeepPercent = XboxFlag(xbProfiles, profileKey, pr => pr.XboxKeepPercent, settings.OfficialSanXboxKeepThemePercent);
                var xboxInlineTrophy = XboxFlag(xbProfiles, profileKey, pr => pr.XboxTrophy, settings.OfficialSanXboxInlineTrophy);
                var xboxTint = XboxFlag(xbProfiles, profileKey, pr => pr.XboxTint, settings.OfficialSanXboxTintEmblem);
                var xboxRarityText = XboxFlag(xbProfiles, profileKey, pr => pr.XboxRarityText, settings.OfficialSanXboxRarityText);
                var xboxTrophyWord = XboxFlag(xbProfiles, profileKey, pr => pr.XboxTrophyWord, settings.OfficialSanXboxTrophyWord);
                var trophyChoice = XboxPick(xbProfiles, profileKey, pr => pr.XboxTrophyStyle);
                var xboxTrophyStyle = trophyChoice == OfficialSanXboxTrophyChoice.PlayStation ? OfficialSanXboxTrophyStyle.PlayStation
                    : trophyChoice == OfficialSanXboxTrophyChoice.Rarity ? OfficialSanXboxTrophyStyle.Rarity
                    : settings.OfficialSanXboxTrophyStyle;
                var iconFitChoice = XboxPick(xbProfiles, profileKey, pr => pr.XboxIconFit);
                var xboxIconFit = iconFitChoice == OfficialSanXboxIconFitChoice.Fill ? "fill"
                    : iconFitChoice == OfficialSanXboxIconFitChoice.Balanced ? "balanced"
                    : iconFitChoice == OfficialSanXboxIconFitChoice.Fit ? "fit"
                    : settings.OfficialSanXboxIconFit == OfficialSanXboxIconFit.Fill ? "fill"
                    : settings.OfficialSanXboxIconFit == OfficialSanXboxIconFit.Fit ? "fit" : "balanced";
                var scoreChoice = XboxPick(xbProfiles, profileKey, pr => pr.XboxScore);
                var xboxScoreFallback = scoreChoice == OfficialSanXboxScoreChoice.Prestige ? OfficialSanScoreFallback.Prestige
                    : scoreChoice == OfficialSanXboxScoreChoice.None ? OfficialSanScoreFallback.None
                    : scoreChoice == OfficialSanXboxScoreChoice.Collection ? OfficialSanScoreFallback.Collection
                    : settings.OfficialSanXboxScoreFallback;
                var keepThemePercent = xboxEmblem && xboxKeepPercent;
                var pillShow = hasPercent && !completion && !(capstone && !completion) &&
                               !keepThemePercent &&
                               settings.OfficialSanPercentMode != OfficialSanPercentMode.Never;

                // The trophy shown before "Achievement unlocked": one of PA's own trophies (the custom
                // images from Display settings when set, otherwise the drawn ones), rendered to a PNG
                // for the host page. Empty keeps the theme's own trophy image.
                var xboxTrophyPath = string.Empty;
                if (xboxEmblem && xboxInlineTrophy)
                {
                    // PlayStation style: the grade the unlock carried; when it carried none, the grade the achievement
                    // lists show (the merged data, an Exophase PlayStation source's grades included). A test card has no
                    // real achievement, so it shows a sample grade for its tier to make the style visible.
                    var inlineGrade = trophy;
                    var gradeSource = "unlock";
                    if (xboxTrophyStyle == OfficialSanXboxTrophyStyle.PlayStation && !completion && !capstone)
                    {
                        if (string.IsNullOrEmpty(inlineGrade) && forcedProfileKey == null)
                        {
                            inlineGrade = LookUpTrophyGrade(game, context?.ApiName, achievementName);
                            gradeSource = "achievement data";
                        }
                        else if (string.IsNullOrEmpty(inlineGrade))
                        {
                            inlineGrade = SampleTrophyGrade(forcedProfileKey);
                            gradeSource = "test sample";
                        }

                        ForkLog.Wrap(_logger)?.Info(string.IsNullOrEmpty(inlineGrade)
                            ? "[OfficialSan] Inline trophy: PlayStation style, but '" + achievementName + "' has no PlayStation trophy grade; showing the rarity badge."
                            : "[OfficialSan] Inline trophy: PlayStation style, '" + achievementName + "' is " + inlineGrade + " (from the " + gradeSource + ").");
                    }

                    xboxTrophyPath = RenderPaTrophyPath(
                        PickPaTrophy(_settings?.Persisted, xboxTrophyStyle, tier, inlineGrade, completion, capstone));
                }

                // Aether: the same PA trophy, for both the floating trophy and the inline one. The grade comes
                // from the unlock first, then the merged achievement data (native PlayStation, Exophase or the
                // estimated grades); a capstone shows the Capstone Platinum trophy.
                var aetherTrophyPath = string.Empty;
                var aetherGrade = string.Empty;
                // A theme with "aetherlook": "plat" (the Ultra Rare variant) keeps its own platinum trophy art.
                var aetherKeepsOwnTrophy = tbhbStyle &&
                    string.Equals(theme.Customisation?["aetherlook"]?.ToString(), "plat", StringComparison.OrdinalIgnoreCase);
                if (tbhbStyle && settings.OfficialSanAetherPaTrophy && !aetherKeepsOwnTrophy)
                {
                    aetherGrade = trophy;
                    if (settings.OfficialSanAetherTrophyStyle == OfficialSanXboxTrophyStyle.PlayStation && !completion && !capstone)
                    {
                        if (string.IsNullOrEmpty(aetherGrade) && forcedProfileKey == null)
                        {
                            aetherGrade = LookUpTrophyGrade(game, context?.ApiName, achievementName);
                        }
                        else if (string.IsNullOrEmpty(aetherGrade))
                        {
                            aetherGrade = SampleTrophyGrade(forcedProfileKey);
                        }
                    }

                    aetherTrophyPath = RenderPaTrophyPath(
                        PickPaTrophy(_settings?.Persisted, settings.OfficialSanAetherTrophyStyle, tier, aetherGrade, completion, capstone), 192);
                    ForkLog.Wrap(_logger)?.Info("[OfficialSan] Aether: '" + achievementName + "' trophy " +
                                                (string.IsNullOrEmpty(aetherTrophyPath) ? "unavailable; keeping the theme's art." : "from PA (" + (string.IsNullOrEmpty(aetherGrade) ? "rarity" : aetherGrade) + ")."));
                }

                // Laurel around the emblem: the Mythic one for full completion and capstones, the Rare one otherwise.
                var xboxLaurel = xboxEmblem && XboxFlag(xbProfiles, profileKey, pr => pr.XboxLaurel,
                    XboxLaurelDefault(settings.OfficialSanXboxLaurel, completion, capstone, tier));
                var xboxLaurelKind = completion || capstone ? "mythic" : "rare";
                // Rarity percentage bubble on the bottom edge of the emblem circle (at the laurel opening when the laurel is
                // drawn): only when the unlock has a percentage and percentages are not switched off. It replaces the
                // header text percentage and the bubble under the icon.
                var xboxLaurelPercent = xboxEmblem && hasPercent && !completion &&
                                        settings.OfficialSanPercentMode != OfficialSanPercentMode.Never &&
                                        XboxFlag(xbProfiles, profileKey, pr => pr.XboxLaurelPercent, settings.OfficialSanXboxLaurelPercent);
                if (xboxLaurelPercent)
                {
                    keepThemePercent = false;
                    pillShow = false;
                }
                var xboxLaurelPath = string.Empty;
                if (xboxLaurel)
                {
                    var laurelFile = Path.Combine(runtimeRoot, "img", "xbox_laurel_" + xboxLaurelKind + ".gif");
                    if (File.Exists(laurelFile))
                    {
                        xboxLaurelPath = laurelFile;
                    }
                }

                // Score shown in front of the title. An Xbox game's own gamerscore (the unlock's points)
                // wins; otherwise the collection or prestige value of this achievement, per setting.
                int? score = null;
                var scoreUnit = string.Empty;
                if (xboxEmblem && !completion && context != null)
                {
                    if (string.Equals(PointsFamilies.FromProviderKey(providerKey), PointsFamilies.Xbox, StringComparison.OrdinalIgnoreCase) &&
                        context.Points.GetValueOrDefault() > 0)
                    {
                        score = context.Points.Value;
                        scoreUnit = "G";
                    }
                    else if (xboxScoreFallback == OfficialSanScoreFallback.Collection)
                    {
                        score = AchievementScoreCalculator.GetCollectionValue(tier);
                        scoreUnit = "pts";
                    }
                    else if (xboxScoreFallback == OfficialSanScoreFallback.Prestige)
                    {
                        score = AchievementScoreCalculator.GetPrestigeValue(hasPercent ? percent : (double?)null, tier);
                        scoreUnit = "pts";
                    }
                }
                // Unlock text by rarity (Xbox style): common and uncommon keep the base text, Rare and Ultra-Rare get a
                // prefix and the 100% completion is "Mythic". "Trophy" can replace the word "Achievement".
                string xboxUnlockText = null;
                if (xboxEmblem && (xboxRarityText || xboxTrophyWord))
                {
                    var word = xboxTrophyWord ? "Trophy" : "Achievement";
                    var prefix = string.Empty;
                    if (xboxRarityText)
                    {
                        prefix = completion ? "Mythic " : tier >= RarityTier.UltraRare ? "Ultra-Rare " : tier == RarityTier.Rare ? "Rare " : string.Empty;
                    }

                    // The Trophy wording reads "Trophy earned" (the Xbox app's own phrase for trophies).
                    xboxUnlockText = prefix + word + (xboxTrophyWord ? " earned" : " unlocked");
                }

                var pillTier = ToSanTier(tier, false, hasPercent ? percent : double.NaN);
                // Data for the community presets: PA's trophy, the Playnite game icon as the game logo and the grade
                // that colours the tip. The host takes the remaining colours from the background art itself.
                var tbhbData = new JObject
                {
                    ["trophyPath"] = aetherTrophyPath,
                    ["grade"] = aetherGrade,
                    ["logoPath"] = (tbhbStyle ? ResolveTbhbLogo(settings, game, gameIcon) : gameIcon) ?? string.Empty,
                    // A Steam achievement set completion. Not detected yet, so it stays off.
                    ["isSet"] = false
                };
                tbhbData["unlockedCount"] = context?.UnlockedCount ?? 0;
                tbhbData["totalCount"] = context?.TotalCount ?? 0;
                if (aether)
                {
                    var kinds = PlayniteAchievements.Services.Achievements.CategoryKindHelper.Parse(context?.CategoryKind);
                    tbhbData["isDlc"] = kinds.Contains(PlayniteAchievements.Services.Achievements.CategoryKindHelper.Dlc);
                    tbhbData["isUpdate"] = kinds.Contains(PlayniteAchievements.Services.Achievements.CategoryKindHelper.Update);
                    tbhbData["categoryLabel"] = context?.CategoryLabel ?? string.Empty;
                    tbhbData["categoryUnlocked"] = context?.CategoryUnlockedCount ?? 0;
                    tbhbData["categoryTotal"] = context?.CategoryTotalCount ?? 0;
                    tbhbData["unlocked"] = context?.UnlockedCount ?? 0;
                    tbhbData["total"] = context?.TotalCount ?? 0;
                    tbhbData["gameName"] = gameName ?? string.Empty;
                    tbhbData["dlcTag"] = settings.OfficialSanAetherDlcTag;
                    tbhbData["updateTag"] = settings.OfficialSanAetherUpdateTag;
                    tbhbData["progress"] = settings.OfficialSanAetherProgress;
                }
                var payload = new JObject
                {
                    ["paPill"] = new JObject
                    {
                        ["show"] = pillShow,
                        // Aether can draw its own rarity badge instead of the tag.
                        ["themeBadge"] = aether && settings.OfficialSanAetherPercentStyle == "Theme",
                        ["percent"] = hasPercent ? (JToken)new JValue(percent) : JValue.CreateNull(),
                        ["tier"] = pillTier,
                        // Aether's percent tag: the small diamond, or the achievement's rarity icon.
                        ["icon"] = settings.OfficialSanAetherPillRarityIcon ? "rarity" : "diamond",
                        ["size"] = settings.OfficialSanAetherPillSize,
                        ["opacity"] = settings.OfficialSanAetherPillOpacity,
                        ["border"] = settings.OfficialSanAetherPillBorder
                    },
                    // Xbox-style theme layout handled by the host page.
                    ["paXbox"] = new JObject
                    {
                        ["emblem"] = xboxEmblem,
                        ["rightIcon"] = xboxRightIcon,
                        ["rightRing"] = settings.OfficialSanXboxRightRing,
                        ["fontRefLongest"] = xboxEmblem ? (JToken)new JValue(xboxFontRefLongest) : JValue.CreateNull(),
                        ["keepThemePercent"] = keepThemePercent,
                        ["inlineTrophy"] = xboxEmblem && xboxInlineTrophy,
                        ["trophyPath"] = xboxTrophyPath,
                        ["tint"] = xboxTint,
                        ["laurel"] = xboxLaurel,
                        ["laurelKind"] = xboxLaurelKind,
                        ["laurelPath"] = xboxLaurelPath,
                        ["laurelPercent"] = xboxLaurelPercent ? (JToken)new JValue(percent) : JValue.CreateNull(),
                        ["laurelRim"] = XboxFlag(xbProfiles, profileKey, pr => pr.XboxLaurelRim, settings.OfficialSanXboxLaurelRim),
                        ["unlockText"] = xboxUnlockText,
                        ["iconFit"] = xboxIconFit,
                        ["score"] = score.HasValue ? (JToken)new JValue(score.Value) : JValue.CreateNull(),
                        ["scoreUnit"] = scoreUnit
                    },
                    // Aether theme data: PA's trophy, the Playnite game icon as the title icon, the grade that
                    // colours the tip. The host takes the colours from the background art itself.
                    ["paAether"] = aether ? (JToken)tbhbData.DeepClone() : JValue.CreateNull(),
                    ["paTbhb"] = tbhbStyle ? (JToken)tbhbData : JValue.CreateNull(),
                    // Glow colour for themes whose glow follows rarity: the rarity badge colours, never the trophy grade.
                    ["paGlow"] = BuildGlowPayload(settings, tier, completion, capstone),
                    // The host page reports its card's rect to the live blur backdrop, a window under this
                    // one, while the live blur is on.
                    ["paBlur"] = new JObject
                    {
                        ["on"] = slot.LiveBlurEnabled
                    },
                    // Style settings that are not SAN keys (the tint layer); the page implements them.
                    ["paStyle"] = paStyle,
                    ["displayName"] = achievementName ?? string.Empty,
                    ["description"] = achievementDescription ?? string.Empty,
                    ["iconPath"] = iconPath,
                    ["gameIconPath"] = gameIcon,
                    ["headerPath"] = header,
                    ["rarityPct"] = hasPercent ? (JToken)new JValue(percent) : JValue.CreateNull(),
                    ["rarityTier"] = ToSanTier(tier, capstone && !completion, hasPercent ? percent : double.NaN),
                    ["trophyType"] = trophy,
                    ["isRare"] = capstone || completion || tier == RarityTier.Rare || tier == RarityTier.UltraRare,
                    ["isPlatinum"] = completion,
                    ["isPsnPlatinum"] = capstone && !completion,
                    ["hidden"] = settings.OfficialSanShowHiddenAsLocked && context?.IsHidden == true,
                    ["position"] = PositionToSan(position),
                    ["durationMs"] = (int)Math.Round(displaySeconds * 1000.0),
                    ["hdrProbe"] = hdrProbe,
                    ["showRarityPercentage"] = showPercent.HasValue ? (JToken)new JValue(showPercent.Value) : JValue.CreateNull(),
                    ["sanTheme"] = new JObject
                    {
                        ["label"] = theme.Label,
                        ["cacheDir"] = theme.CacheDir,
                        ["preset"] = theme.Preset,
                        ["presetHtml"] = theme.PresetHtml,
                        ["presetDimensions"] = new JObject
                        {
                            ["width"] = theme.BaseWidth,
                            ["height"] = theme.BaseHeight,
                            ["offset"] = theme.Offset
                        },
                        ["runtime"] = new JObject
                        {
                            ["globalCssUrl"] = theme.GlobalCssUrl,
                            ["baseCssUrl"] = theme.BaseCssUrl,
                            ["baseAnimCssUrl"] = theme.BaseAnimCssUrl,
                            ["presetCssUrl"] = theme.PresetCssUrl
                        },
                        ["customisation"] = theme.Customisation
                    }
                };

                if (settings.OfficialSanApplyUpstreamElements)
                {
                    var upstream = BuildUpstreamElementsPayload(providerKey, tier, capstone || completion);
                    if (upstream != null)
                    {
                        payload["upstream"] = upstream;
                    }
                }

                var payloadReadyMs = prepWatch.ElapsedMilliseconds;
                var hostPath = Path.Combine(GetPluginAssemblyDirectory(), "Resources", "Tools", "OfficialSan", "san-host.html");
                if (!File.Exists(hostPath))
                {
                    ForkLog.Wrap(_logger)?.Warn("[OfficialSan] The SAN host page was not found; using the regular renderer.");
                    return false;
                }

                var windowWidth = Math.Max(260, Math.Ceiling((theme.BaseWidth + theme.Offset * 2) * scale));
                var windowHeight = Math.Max(90, Math.Ceiling((theme.BaseHeight + theme.Offset * 2) * scale));
                payload["windowDip"] = new JObject { ["width"] = windowWidth, ["height"] = windowHeight };
                var json = payload.ToString(Newtonsoft.Json.Formatting.None).Replace("</", "<\\/");
                var debug = settings.EnableOverlayDebugLogging;
                var followMonitor = settings.OfficialSanShowOnActiveGameMonitor;

                var soundFile = slot.SoundMode == OfficialSanSoundMode.Theme
                    ? OfficialSanThemeService.FindThemeSound(theme)
                    : slot.SoundMode == OfficialSanSoundMode.File ? slot.SoundPath : string.Empty;
                var soundVolume = slot.SoundVolume;

                // A warm host is a WebView2 window that already loaded the host page, so the unlock only
                // has to hand it the payload. Without one (first notification after start-up) a fresh
                // window is created, which takes noticeably longer.
                var warm = replaying ? null : TakeWarmSanHost();
                var window = warm?.Window;
                var webView = warm?.View;
                var htmlPath = warm?.HtmlPath;
                if (warm == null)
                {
                    var html = File.ReadAllText(hostPath, Encoding.UTF8)
                        .Replace("<!--PA_PAYLOAD-->", "<script>window.__SAN_PAYLOAD__ = " + json + ";</script>" + SantodanReducedEffectsStyleTag());
                    htmlPath = WriteSanWebViewDocumentToTempFile(html);
                    webView = new WebView2 { DefaultBackgroundColor = System.Drawing.Color.Transparent };
                    window = CreateSanOverlayWindow(webView, windowWidth, windowHeight, parked: replaying);
                    if (replaying)
                    {
                        // On screen so the browser keeps painting, but not visible and under everything.
                        window.Topmost = false;
                        window.Opacity = 0.01;
                        KeepReplayWindowBehind(window);
                    }
                }
                else
                {
                    window.Width = windowWidth;
                    window.Height = windowHeight;
                }

                if (!replaying)
                {
                    AttachOverlayTopmostGuard(window, debug);
                }

                // Moves the cards already showing one slot over. Run when this card becomes visible
                // (StartPlayback), not here: the new window is transparent until then, so the old card
                // is still where it should be, and the slide then happens together with this card's own
                // entrance instead of while its page is still loading and the unlock is being handed over.
                Action reflowOthers = null;
                var overlayState = replaying ? null : RegisterOverlayWindow(window, position);
                if (overlayState != null)
                {
                    overlayState.Renderer = "OfficialSAN";
                    overlayState.SanInset = theme.Offset * scale;
                    overlayState.SanCardHeight = theme.BaseHeight * scale;
                    PositionOfficialSanWindow(overlayState, GetOverlayStackIndex(overlayState), followMonitor);

                    // This card took the first slot, so the ones already showing slide one slot over.
                    reflowOthers = () => RepositionActiveOverlayWindows(position, animate: true, skip: overlayState);
                }
                else if (!replaying)
                {
                    PositionOverlayWindow(window, position, 0, followMonitor, debug);
                }

                // The live blur behind the card: a second window under this one, fed by the card
                // rect the page reports. Started once the card is on screen, stopped with the window.
                SanLiveBackdrop liveBackdrop = null;
                string lastCardReport = null;

                window.Closed += (_, __) =>
                {
                    if (replaying)
                    {
                        recipe.Done?.TrySetResult(false);
                    }

                    captureTap?.Stop();
                    if (liveBackdrop != null)
                    {
                        try
                        {
                            liveBackdrop.Dispose();
                            ForkLog.Wrap(_logger)?.Debug($"[OfficialSan] Live blur: {liveBackdrop.Describe()}");
                        }
                        catch { }

                        liveBackdrop = null;
                    }

                    if (overlayState != null)
                    {
                        UnregisterOverlayWindow(overlayState);
                    }

                    try { webView.Dispose(); } catch { }
                    TryDeleteSanWebViewDocument(htmlPath);
                    try { onSlotReleased?.Invoke(); } catch { }
                };

                // The sound and the display timer start when the page reports that it drew the
                // notification, so the sound is never heard before the card is on screen. SAN animates
                // itself out at the end of its display time; the window only has to outlive that, with
                // a little slack for the exit animation.
                var started = false;
                var prepMs = prepWatch.ElapsedMilliseconds;
                var showStopwatch = System.Diagnostics.Stopwatch.StartNew();
                DispatcherTimer readyFallback = null;
                void StartPlayback()
                {
                    if (started)
                    {
                        return;
                    }

                    started = true;
                    ForkLog.Wrap(_logger)?.Info($"[OfficialSan] '{achievementName}' on screen {prepMs + showStopwatch.ElapsedMilliseconds} ms after the unlock reached the notifier ({prepMs} ms preparing - payload ready at {payloadReadyMs} ms - and {showStopwatch.ElapsedMilliseconds} ms showing; {(warm != null ? "warm" : "cold")}).");
                    try { readyFallback?.Stop(); } catch { }

                    if (replaying)
                    {
                        var replayTransition = Math.Max(50.0, theme.Customisation?["transition"]?.Value<double?>() ?? 150.0);
                        var replayTransitionMs = Math.Max(50.0, Math.Min(replayTransition, Math.Floor(displaySeconds * 1000.0 / 16.0)));
                        async System.Threading.Tasks.Task RunSanReplay()
                        {
                            var replayOk = false;
                            try
                            {
                                replayOk = await recipe.ReplayTap.RunReplayAsync(
                                    webView, windowWidth, windowHeight, theme.Offset * scale,
                                    displaySeconds * 1000.0, Math.Max(900.0, replayTransitionMs * 9.0),
                                    recipe.Fps, recipe.Token);
                            }
                            catch (Exception ex)
                            {
                                ForkLog.Wrap(_logger)?.Warn(ex, "[OfficialSan] The card replay failed.");
                            }

                            recipe.Done?.TrySetResult(replayOk);
                            try { window.Close(); } catch { }
                        }

                        _ = RunSanReplay();
                        return;
                    }

                    // The card's first visible frame: the capture pipeline's unlock-moment pop-up.
                    // The page animates in --transition steps and has finished opening after eight, so
                    // the screenshot takes the card a little after that.
                    if (captureTap != null)
                    {
                        try
                        {
                            var requestedTransition = Math.Max(50.0, theme.Customisation?["transition"]?.Value<double?>() ?? 150.0);
                            var transitionMs = Math.Max(50.0, Math.Min(requestedTransition, Math.Floor(displaySeconds * 1000.0 / 16.0)));
                            // Where the live card sits, so the screenshot and clip put the card in the same
                            // corner, the same distance from the screen edge (the taskbar side keeps
                            // its reserved strip, as the live card does).
                            var liveCorner = ToCaptureCorner(position);
                            ReadMonitorEdgeReserve(window, out var edgeLeft, out var edgeTop, out var edgeRight, out var edgeBottom);
                            var liveHorizontal = liveCorner.Horizontal();
                            var liveGapX = liveHorizontal == PlayniteAchievements.Models.Settings.ToastHorizontalAlignment.Center
                                ? 0.0
                                : liveHorizontal == PlayniteAchievements.Models.Settings.ToastHorizontalAlignment.Right ? edgeRight : edgeLeft;
                            var liveGapY = liveCorner.IsBottom() ? edgeBottom : edgeTop;
                            captureTap.Start(
                                webView, windowWidth, windowHeight, theme.Offset * scale,
                                displaySeconds * 1000.0, Math.Max(900.0, transitionMs * 9.0),
                                liveCorner, liveGapX, liveGapY);
                        }
                        catch (Exception ex)
                        {
                            captureTap.MarkFailed();
                            ForkLog.Wrap(_logger)?.Debug(ex, "[OfficialSan] The capture tap could not start.");
                        }
                    }

                    var reflow = reflowOthers;
                    reflowOthers = null;
                    try { reflow?.Invoke(); } catch { }

                    if (slot.LiveBlurEnabled && liveBackdrop == null)
                    {
                        // The running game's window gives the lowest-latency capture; a test from the
                        // settings page (no game) falls back to capturing the monitor.
                        var gameHwnd = IntPtr.Zero;
                        try
                        {
                            var pid = game != null ? GameProcessIdResolver?.Invoke(game.Id) : null;
                            if (pid.HasValue)
                            {
                                gameHwnd = (_sanScreenshotService ?? (_sanScreenshotService = new UnlockScreenshotService(_logger)))
                                    .ResolveGameWindowHandle(pid);
                            }
                        }
                        catch { }

                        liveBackdrop = SanLiveBackdrop.TryStart(
                            window, slot.LiveBlurStrength, gameHwnd, out var blurSkipped,
                            _settings?.Persisted?.NotificationsVisibleToScreenCapture ?? true);
                        if (liveBackdrop != null)
                        {
                            // The page may already have reported its card before the backdrop existed.
                            liveBackdrop.UpdateCard(lastCardReport);
                        }
                        else if (blurSkipped != null)
                        {
                            ForkLog.Wrap(_logger)?.Info($"[OfficialSan] Live blur: not started ({blurSkipped}).");
                        }
                    }

                    var closeTimer = new DispatcherTimer
                    {
                        Interval = TimeSpan.FromMilliseconds(Math.Max(1500, displaySeconds * 1000.0) + 1500)
                    };
                    closeTimer.Tick += (_, __) =>
                    {
                        closeTimer.Stop();
                        if (overlayState != null)
                        {
                            overlayState.IsClosing = true;
                        }

                        try { window.Close(); } catch { }
                    };
                    if (overlayState != null)
                    {
                        overlayState.CloseTimer = closeTimer;
                    }

                    closeTimer.Start();
                    DispatcherTimer heldSlotTimer = null;

                    // The screen slot frees as soon as the notification has played and animated out,
                    // not when its (invisible) window is finally closed, so a queued capstone or
                    // 100% notification follows straight after.
                    if (onSlotReleased != null)
                    {
                        var slotTimer = new DispatcherTimer
                        {
                            Interval = TimeSpan.FromMilliseconds(Math.Max(1500, displaySeconds * 1000.0) + SanExitAnimationMs)
                        };
                        slotTimer.Tick += (_, __) =>
                        {
                            slotTimer.Stop();
                            try { onSlotReleased(); } catch { }
                        };
                        slotTimer.Start();
                        heldSlotTimer = slotTimer;
                    }

                    if (settings.OfficialSanPs5Expand &&
                        string.Equals(theme.Preset, "tbhb-ps5", StringComparison.OrdinalIgnoreCase))
                    {
                        WatchSanExpand(window, webView, position.ToString(), () =>
                        {
                            // 15 more seconds to read it; queued cards wait, and restacking leaves it alone.
                            heldSlotTimer?.Stop();
                            closeTimer.Stop();
                            closeTimer.Interval += TimeSpan.FromSeconds(15);
                            closeTimer.Start();
                            if (overlayState != null)
                            {
                                overlayState.IsClosing = true;
                            }
                        });
                    }

                    PlayOfficialSanSound(soundFile, soundVolume);
                }

                // If the page never reports back (a broken theme), still play and still close.
                readyFallback = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
                readyFallback.Tick += (_, __) => StartPlayback();
                readyFallback.Start();

                void Hook(Microsoft.Web.WebView2.Core.CoreWebView2 core)
                {
                    core.WebMessageReceived += (_, e) =>
                    {
                        string message = null;
                        try { message = e.TryGetWebMessageAsString(); } catch { }
                        if (message != null && message.StartsWith("san-ready", StringComparison.Ordinal))
                        {
                            ForkLog.Wrap(_logger)?.Debug($"[OfficialSan] Page timings ({message}); {showStopwatch.ElapsedMilliseconds} ms since hand-off.");
                            window.Dispatcher.BeginInvoke(new Action(StartPlayback));
                        }
                        else if (message != null && message.StartsWith("hdr-probe|", StringComparison.Ordinal))
                        {
                            var probeReport = message.Substring("hdr-probe|".Length);
                            ForkLog.Wrap(_logger)?.Info("[HdrProbe] " + probeReport);
                            try { System.Windows.Clipboard.SetText("[HdrProbe] " + probeReport); } catch { }
                        }
                        else if (SanLiveBackdrop.IsCardReport(message))
                        {
                            lastCardReport = message;
                            liveBackdrop?.UpdateCard(message);
                        }
                    };
                }

                if (warm != null)
                {
                    Hook(webView.CoreWebView2);
                    // The window has only just been moved from its parking spot to the screen. Give the
                    // browser a couple of frames to start painting there before the notification starts
                    // animating; otherwise the first frames are drawn half transparent / out of step.
                    // Send priority: a plain DispatcherTimer runs at Background priority, below every
                    // render and animation tick, so while another card was busy (its live blur, a stack
                    // slide) this hand-off waited for the UI thread to go idle: about 300 ms later in the
                    // logs whenever a card was already on screen, against ~25 ms when it was not.
                    var kick = new DispatcherTimer(DispatcherPriority.Send) { Interval = TimeSpan.FromMilliseconds(25) };
                    kick.Tick += (_, __) =>
                    {
                        kick.Stop();
                        try { webView.CoreWebView2.ExecuteScriptAsync("window.__sanCb(" + json + ");"); }
                        catch (Exception ex) { ForkLog.Wrap(_logger)?.Warn(ex, "[OfficialSan] Could not hand the unlock to the warm SAN host."); }
                    };
                    kick.Start();
                }
                else
                {
                    window.Loaded += async (_, __) =>
                    {
                        try
                        {
                            var environment = await GetSanWebView2EnvironmentAsync();
                            await webView.EnsureCoreWebView2Async(environment);
                            webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                            webView.CoreWebView2.Settings.AreDevToolsEnabled = false;
                            Hook(webView.CoreWebView2);
                            webView.CoreWebView2.Navigate(new Uri(htmlPath).AbsoluteUri);
                        }
                        catch (Exception ex)
                        {
                            ForkLog.Wrap(_logger)?.Warn(ex, "[OfficialSan] Failed to initialize the SAN WebView2 overlay.");
                            try { window.Close(); } catch { }
                        }
                    };

                    window.Show();
                }

                ForkLog.Wrap(_logger)?.Info($"[OfficialSan] Showing '{achievementName}' ({profileKey}{(usedAlt ? ", second theme" : string.Empty)}) with theme '{theme.Label}' (preset '{theme.Preset}', {(warm != null ? "warm host" : "cold start")}).");

                // Get the next warm host ready while this one is on screen.
                try
                {
                    if (!replaying)
                    {
                        Application.Current?.Dispatcher.BeginInvoke(
                            new Action(PrewarmOfficialSan),
                            DispatcherPriority.ApplicationIdle);
                    }
                }
                catch
                {
                }

                return true;
            }
            catch (Exception ex)
            {
                ForkLog.Wrap(_logger)?.Warn(ex, "[OfficialSan] Failed to render the official SAN notification; using the regular renderer.");
                return false;
            }
        }

        // ---- Card replay (Instant Replay clips with the card drawn on afterwards) ----------------

        /// <summary>Everything needed to show an unlock's SAN card again, and the state of a replay run.</summary>
        internal sealed class SanReplayRecipe
        {
            public string GameName;
            public string AchievementName;
            public string IconPath;
            public string ProviderKey;
            public string Description;
            public string Rarity;
            public string Trophy;
            public LocalSettings Settings;
            public Game Game;
            public AchievementUnlockNotificationItem Item;

            /// <summary>Which of the two themes the live card used; null when it did not say.</summary>
            public bool? UsedAlt;

            // Set for a replay run.
            public bool Replaying;
            public int Fps;
            public System.Threading.CancellationToken Token;
            public SanCaptureTap ReplayTap;
            public System.Threading.Tasks.TaskCompletionSource<bool> Done;
        }

        private static class SanReplayRegistry
        {
            private static readonly object Gate = new object();
            private static readonly Dictionary<string, SanReplayRecipe> Recipes =
                new Dictionary<string, SanReplayRecipe>(StringComparer.Ordinal);

            private static string Key(Guid gameId, string name) =>
                gameId.ToString("N") + "|" + (name ?? string.Empty).Trim().ToLowerInvariant();

            public static void Add(Guid gameId, string name, SanReplayRecipe recipe)
            {
                lock (Gate)
                {
                    if (Recipes.Count > 200)
                    {
                        Recipes.Clear();
                    }

                    Recipes[Key(gameId, name)] = recipe;
                }
            }

            public static SanReplayRecipe Take(Guid gameId, string name)
            {
                lock (Gate)
                {
                    var key = Key(gameId, name);
                    if (Recipes.TryGetValue(key, out var recipe))
                    {
                        Recipes.Remove(key);
                        return recipe;
                    }
                }

                return null;
            }
        }

        /// <summary>
        /// Plays an unlock's SAN card back in a hidden window at exact times and returns its frames,
        /// or null when it cannot be replayed (no recipe, the card failed, nothing was captured).
        /// Used after the game has closed, one card at a time.
        /// </summary>
        internal async System.Threading.Tasks.Task<PlayniteAchievements.Services.Capture.ToastOverlayTrack> ReplaySanCardAsync(
            Guid gameId, string achievementName, int fps)
        {
            var recipe = SanReplayRegistry.Take(gameId, achievementName);
            if (recipe == null)
            {
                ForkLog.Wrap(_logger)?.Info($"[OfficialSan] No card to replay for '{achievementName}'.");
                return null;
            }

            recipe.Replaying = true;
            recipe.Fps = fps;
            recipe.Token = System.Threading.CancellationToken.None;
            recipe.ReplayTap = SanCaptureTap.CreateDetached(gameId, achievementName, _logger);
            recipe.Done = new System.Threading.Tasks.TaskCompletionSource<bool>(
                System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);

            // The live show consumed the unlock's context; the replay needs it again.
            RememberOfficialSanContext(recipe.GameName, recipe.Item);

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null)
            {
                return null;
            }

            try
            {
                var shown = await dispatcher.InvokeAsync(() => TryShowOfficialSanNotification(
                    recipe.GameName, recipe.AchievementName, recipe.IconPath, recipe.ProviderKey,
                    recipe.Settings, recipe.Game, recipe.Description, recipe.Rarity, recipe.Trophy,
                    recipe: recipe));
                if (!shown)
                {
                    return null;
                }

                var finished = await System.Threading.Tasks.Task.WhenAny(
                    recipe.Done.Task, System.Threading.Tasks.Task.Delay(TimeSpan.FromMinutes(6)));
                if (finished != recipe.Done.Task || !recipe.Done.Task.Result || !recipe.ReplayTap.HasFrames)
                {
                    ForkLog.Wrap(_logger)?.Warn($"[OfficialSan] The card replay for '{achievementName}' produced no frames.");
                    return null;
                }

                return recipe.ReplayTap.ReplayTrack;
            }
            catch (Exception ex)
            {
                ForkLog.Wrap(_logger)?.Warn(ex, $"[OfficialSan] The card replay for '{achievementName}' failed.");
                return null;
            }
        }

        private static readonly IntPtr HwndBottom = new IntPtr(1);

        /// <summary>
        /// Keeps a replay's hidden card window under every other window, so the only place it can
        /// show is a bare desktop. It has to be on screen for the browser to keep painting, and a
        /// window's own opacity does not reach a WebView2, so its place in the stacking order is
        /// what keeps it out of the way. Re-applied now and then because showing a window raises it.
        /// </summary>
        private static void KeepReplayWindowBehind(Window window)
        {
            void Push()
            {
                try
                {
                    var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
                    if (handle != IntPtr.Zero)
                    {
                        SetWindowPos(
                            handle, HwndBottom, 0, 0, 0, 0,
                            SetWindowPosNoSize | SetWindowPosNoMove | SetWindowPosNoActivate);
                    }
                }
                catch
                {
                }
            }

            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += (_, __) => Push();
            window.SourceInitialized += (_, __) => Push();
            window.Loaded += (_, __) =>
            {
                Push();
                timer.Start();
            };
            window.ContentRendered += (_, __) => Push();
            window.Closed += (_, __) => timer.Stop();
        }

        // ---- Warm WebView2 host + window helpers -----------------------------------------------

        private sealed class SanWarmHost
        {
            public Window Window;
            public WebView2 View;
            public string HtmlPath;
            public bool Ready;
        }

        private static SanWarmHost _sanWarmHost;
        private static bool _sanWarmBuilding;

        private static Window CreateSanOverlayWindow(WebView2 webView, double width, double height, bool parked = false)
        {
            var window = new Window
            {
                Content = webView,
                Width = width,
                Height = height,
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                Topmost = true,
                ShowInTaskbar = false,
                ShowActivated = false,
                IsHitTestVisible = false,
                Focusable = false
            };

            if (parked)
            {
                // Windows decides a window's DPI from the monitor it is created on. A window parked far
                // off-screen gets 100%, so WebView2 renders at half size on a 200% display and the
                // notification ends up small and off-centre. Park it in the real work area instead, at a
                // size too small to matter.
                var work = SystemParameters.WorkArea;
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Left = work.Right - width;
                window.Top = work.Top;
            }

            return window;
        }

        private SanWarmHost TakeWarmSanHost()
        {
            var host = _sanWarmHost;
            if (host == null || !host.Ready)
            {
                return null;
            }

            _sanWarmHost = null;
            return host;
        }

        /// <summary>
        /// Loads the SAN host page into a hidden WebView2 window ahead of time (and again after every
        /// notification), so an unlock appears without waiting for the browser to start and the page to
        /// load. Safe to call repeatedly; does nothing when the official SAN template is off.
        /// </summary>
        public void PrewarmOfficialSan()
        {
            try
            {
                if (_sanWarmHost != null || _sanWarmBuilding)
                {
                    return;
                }

                var settings = Providers.ProviderRegistry.Settings<LocalSettings>();
                if (settings == null || !settings.UseOfficialSanTemplate)
                {
                    return;
                }

                if (!ShouldPreloadSantodanNotificationBrowser())
                {
                    return;
                }

                var hostPath = Path.Combine(GetPluginAssemblyDirectory(), "Resources", "Tools", "OfficialSan", "san-host.html");
                if (!File.Exists(hostPath))
                {
                    return;
                }

                _sanWarmBuilding = true;
                var webView = new WebView2 { DefaultBackgroundColor = System.Drawing.Color.Transparent };
                var window = CreateSanOverlayWindow(webView, 6, 6, parked: true);
                var host = new SanWarmHost { Window = window, View = webView };

                window.Loaded += async (_, __) =>
                {
                    try
                    {
                        var environment = await GetSanWebView2EnvironmentAsync();
                        await webView.EnsureCoreWebView2Async(environment);
                        webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                        webView.CoreWebView2.Settings.AreDevToolsEnabled = false;
                        var html = File.ReadAllText(hostPath, Encoding.UTF8).Replace("<!--PA_PAYLOAD-->", SantodanReducedEffectsStyleTag());
                        host.HtmlPath = WriteSanWebViewDocumentToTempFile(html);
                        webView.CoreWebView2.NavigationCompleted += (s, e) =>
                        {
                            host.Ready = e.IsSuccess;
                            _sanWarmBuilding = false;
                        };
                        webView.CoreWebView2.Navigate(new Uri(host.HtmlPath).AbsoluteUri);
                    }
                    catch (Exception ex)
                    {
                        ForkLog.Wrap(_logger)?.Warn(ex, "[OfficialSan] Could not warm up the SAN WebView2 host.");
                        _sanWarmBuilding = false;
                        if (ReferenceEquals(_sanWarmHost, host))
                        {
                            _sanWarmHost = null;
                        }

                        try { window.Close(); } catch { }
                    }
                };

                _sanWarmHost = host;
                window.Show();
            }
            catch (Exception ex)
            {
                _sanWarmBuilding = false;
                ForkLog.Wrap(_logger)?.Warn(ex, "[OfficialSan] Warm-up failed.");
            }
        }

        /// <summary>
        /// Places an official-SAN window flush against its screen corner, the way the Achievements app
        /// does: the theme already carries a transparent margin round its card, so no extra margin is
        /// added. Stacked cards are spaced by their visible edges (margins overlap).
        /// </summary>
        private void PositionOfficialSanWindow(OverlayWindowState state, int stackIndex, bool followActiveGameMonitor, bool animate = false)
        {
            var window = state?.Window;
            if (window == null)
            {
                return;
            }

            var workArea = followActiveGameMonitor
                ? GetForegroundMonitorWorkArea(out _)
                : SystemParameters.WorkArea;
            var height = GetOverlayWindowHeight(window);
            var inset = Math.Max(0, state.SanInset);
            var card = state.SanCardHeight > 0 ? state.SanCardHeight : Math.Max(1, height - inset * 2);
            var visibleGap = Math.Max(1.0, Math.Round((inset * 2 + 8) * 0.15));
            var stackOffset = Math.Max(0, stackIndex) * (card + visibleGap);

            double left, top;
            switch (state.Position)
            {
                case LocalUnlockOverlayPosition.TopLeft:
                    left = workArea.Left;
                    top = workArea.Top + stackOffset;
                    break;
                case LocalUnlockOverlayPosition.TopCenter:
                    left = workArea.Left + ((workArea.Width - window.Width) / 2);
                    top = workArea.Top + stackOffset;
                    break;
                case LocalUnlockOverlayPosition.BottomLeft:
                    left = workArea.Left;
                    top = workArea.Bottom - height - stackOffset;
                    break;
                case LocalUnlockOverlayPosition.BottomCenter:
                    left = workArea.Left + ((workArea.Width - window.Width) / 2);
                    top = workArea.Bottom - height - stackOffset;
                    break;
                case LocalUnlockOverlayPosition.BottomRight:
                    left = workArea.Right - window.Width;
                    top = workArea.Bottom - height - stackOffset;
                    break;
                default:
                    left = workArea.Right - window.Width;
                    top = workArea.Top + stackOffset;
                    break;
            }

            window.Left = left;

            // Read before the new value is set: while a slide is running this is where the card is now,
            // so a second move in quick succession carries on from there instead of jumping.
            var from = window.Top;
            window.Top = top;
            if (animate && !ReducedSantodanNotificationEffects && window.IsVisible && Math.Abs(from - top) > 0.5)
            {
                // Slide to the new slot. The window's own base value is already the destination, so
                // when the animation ends (or is replaced) the card simply stays there.
                window.BeginAnimation(Window.TopProperty, new DoubleAnimation
                {
                    From = from,
                    To = top,
                    Duration = TimeSpan.FromMilliseconds(StackSlideMilliseconds),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                    FillBehavior = FillBehavior.Stop
                });
            }
            else
            {
                window.BeginAnimation(Window.TopProperty, null);
            }
        }

        /// <summary>How long a card takes to slide to its new slot when the stack changes.</summary>
        private const double StackSlideMilliseconds = 280;
    }
}
