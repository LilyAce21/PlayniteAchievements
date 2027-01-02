using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using PlayniteAchievements.Models.Settings;
using PlayniteAchievements.Services;
using PlayniteAchievements.Services.Notifications;

namespace PlayniteAchievements.Views
{
    /// <summary>Saved SAN setups and the one-click quick starts built from the bundled themes.</summary>
    public partial class LegacyNotificationSettingsControl
    {
        private Providers.Local.LocalSettings SanLocalSettings =>
            _providerRegistry?.GetSettingsForEdit("Local") as Providers.Local.LocalSettings;

        private string SanUserData => _plugin.GetPluginUserDataPath();

        private void SanPresetCombo_Loaded(object sender, RoutedEventArgs e)
        {
            RefreshSanPresetList(null);
        }

        private void RefreshSanPresetList(string select)
        {
            if (SanPresetCombo == null)
            {
                return;
            }

            try
            {
                var names = SanSettingsPresets.List(SanUserData);
                SanPresetCombo.ItemsSource = names;
                SanPresetCombo.SelectedItem = select != null && names.Contains(select) ? select : null;
            }
            catch (Exception ex)
            {
                _logger?.Warn("[OfficialSan] Could not list saved presets: " + ex.Message);
            }
        }

        private string SelectedSanPreset => SanPresetCombo?.SelectedItem as string;

        private string AskSanPresetName(string message, string suggestion)
        {
            var answer = _plugin?.PlayniteApi?.Dialogs?.SelectString(message, "SAN presets", suggestion ?? string.Empty);
            return answer != null && answer.Result && !string.IsNullOrWhiteSpace(answer.SelectedString)
                ? answer.SelectedString.Trim()
                : null;
        }

        private void ShowSanMessage(string text)
        {
            _plugin?.PlayniteApi?.Dialogs?.ShowMessage(text, "SAN presets");
        }

        private void SanPresetSave_Click(object sender, RoutedEventArgs e)
        {
            var settings = SanLocalSettings;
            if (settings == null)
            {
                return;
            }

            var name = AskSanPresetName("Name for this setup:", SelectedSanPreset);
            if (name == null)
            {
                return;
            }

            try
            {
                if (SanSettingsPresets.List(SanUserData).Contains(name, StringComparer.OrdinalIgnoreCase) &&
                    _plugin.PlayniteApi.Dialogs.ShowMessage("A preset named '" + name + "' already exists. Replace it?",
                        "SAN presets", MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                {
                    return;
                }

                SanSettingsPresets.Save(SanUserData, name, settings);
                RefreshSanPresetList(name);
            }
            catch (Exception ex)
            {
                ShowSanMessage("Could not save the preset: " + ex.Message);
            }
        }

        private void SanPresetUpdate_Click(object sender, RoutedEventArgs e)
        {
            var settings = SanLocalSettings;
            var name = SelectedSanPreset;
            if (settings == null || name == null)
            {
                ShowSanMessage("Pick a saved preset first.");
                return;
            }

            if (_plugin.PlayniteApi.Dialogs.ShowMessage("Replace '" + name + "' with your current settings?",
                    "SAN presets", MessageBoxButton.YesNo) != MessageBoxResult.Yes)
            {
                return;
            }

            try
            {
                SanSettingsPresets.Save(SanUserData, name, settings);
            }
            catch (Exception ex)
            {
                ShowSanMessage("Could not update the preset: " + ex.Message);
            }
        }

        private void SanPresetApply_Click(object sender, RoutedEventArgs e)
        {
            var settings = SanLocalSettings;
            var name = SelectedSanPreset;
            if (settings == null || name == null)
            {
                ShowSanMessage("Pick a saved preset first.");
                return;
            }

            try
            {
                SanSettingsPresets.Apply(settings, SanSettingsPresets.Read(SanUserData, name));
            }
            catch (Exception ex)
            {
                ShowSanMessage("Could not load the preset: " + ex.Message);
            }
        }

        private void SanPresetRename_Click(object sender, RoutedEventArgs e)
        {
            var name = SelectedSanPreset;
            if (name == null)
            {
                ShowSanMessage("Pick a saved preset first.");
                return;
            }

            var newName = AskSanPresetName("New name:", name);
            if (newName == null || string.Equals(newName, name, StringComparison.Ordinal))
            {
                return;
            }

            try
            {
                SanSettingsPresets.Rename(SanUserData, name, newName);
                RefreshSanPresetList(newName);
            }
            catch (Exception ex)
            {
                ShowSanMessage("Could not rename the preset: " + ex.Message);
            }
        }

        private void SanPresetDelete_Click(object sender, RoutedEventArgs e)
        {
            var name = SelectedSanPreset;
            if (name == null)
            {
                ShowSanMessage("Pick a saved preset first.");
                return;
            }

            if (_plugin.PlayniteApi.Dialogs.ShowMessage("Delete the preset '" + name + "'?",
                    "SAN presets", MessageBoxButton.YesNo) != MessageBoxResult.Yes)
            {
                return;
            }

            try
            {
                SanSettingsPresets.Delete(SanUserData, name);
                RefreshSanPresetList(null);
            }
            catch (Exception ex)
            {
                ShowSanMessage("Could not delete the preset: " + ex.Message);
            }
        }

        private void SanPresetExport_Click(object sender, RoutedEventArgs e)
        {
            var name = SelectedSanPreset;
            if (name == null)
            {
                ShowSanMessage("Pick a saved preset first.");
                return;
            }

            var destination = _plugin?.PlayniteApi?.Dialogs?.SaveFile("SAN preset|*.json");
            if (string.IsNullOrWhiteSpace(destination))
            {
                return;
            }

            try
            {
                SanSettingsPresets.Export(SanUserData, name, destination);
            }
            catch (Exception ex)
            {
                ShowSanMessage("Could not export the preset: " + ex.Message);
            }
        }

        private void SanPresetImport_Click(object sender, RoutedEventArgs e)
        {
            var source = _plugin?.PlayniteApi?.Dialogs?.SelectFile("SAN preset|*.json|All files|*.*");
            if (string.IsNullOrWhiteSpace(source))
            {
                return;
            }

            try
            {
                RefreshSanPresetList(SanSettingsPresets.Import(SanUserData, source));
            }
            catch (Exception ex)
            {
                ShowSanMessage("Could not import the preset: " + ex.Message);
            }
        }

        /// <summary>Fills the Bronze / Silver / Gold tabs from the Common / Uncommon / Rare tabs.</summary>
        private void OfficialSanCopyRarityToTrophy_Click(object sender, RoutedEventArgs e)
        {
            var profiles = SanLocalSettings?.OfficialSanProfiles;
            if (profiles == null)
            {
                return;
            }

            if (_plugin.PlayniteApi.Dialogs.ShowMessage(
                    "Copy the Common, Uncommon and Rare tabs (themes, sounds and options) into Bronze, Silver and Gold? This replaces what is on those three trophy tabs.",
                    "SAN tiers", MessageBoxButton.YesNo) != MessageBoxResult.Yes)
            {
                return;
            }

            try
            {
                profiles.Bronze = CloneSanProfile(profiles.Common);
                profiles.Silver = CloneSanProfile(profiles.Uncommon);
                profiles.Gold = CloneSanProfile(profiles.Rare);
            }
            catch (Exception ex)
            {
                ShowSanMessage("Could not copy the tabs: " + ex.Message);
            }
        }

        private static OfficialSanProfile CloneSanProfile(OfficialSanProfile source)
        {
            return Newtonsoft.Json.Linq.JObject.FromObject(source).ToObject<OfficialSanProfile>();
        }

        /// <summary>Experimental: shows the HDR probe card (see NotificationPublisher.ShowHdrProbe).</summary>
        // These two are the plugin's own progress settings, not part of the Local provider's.
        private void SanProgressThresholds_Loaded(object sender, RoutedEventArgs e) =>
            ((FrameworkElement)sender).DataContext = _settingsViewModel?.Settings?.Persisted;

        private void SanProgressTest_Click(object sender, RoutedEventArgs e)
        {
            var local = _providerRegistry?.GetSettingsForEdit("Local") as Providers.Local.LocalSettings;
            if (local == null)
            {
                return;
            }

            var game = GetSelectedNotificationPreviewGame();
            var achievement = GetSelectedNotificationPreviewAchievement();
            var publisher = new NotificationPublisher(_plugin?.PlayniteApi, _settingsViewModel?.Settings, _logger);
            var useCover = local.OfficialSanProgressHiddenIconForAll ||
                (achievement?.Hidden == true && _settingsViewModel?.Settings?.Persisted?.ShowHiddenIcon != true);
            publisher.ShowOfficialSanProgress(
                local,
                game,
                new SanProgressInfo
                {
                    Title = local.OfficialSanProgressHideNames
                        ? game?.Name ?? "Current Game"
                        : achievement?.Hidden == true && _settingsViewModel?.Settings?.Persisted?.ShowHiddenTitle != true
                            ? Playnite.SDK.ResourceProvider.GetString("LOCPlayAch_Achievements_HiddenTitle")
                            : achievement?.DisplayName ?? "Test Achievement",
                    IconPath = publisher.SanProgressIcon(useCover, achievement?.LockedIconPath, achievement?.UnlockedIconPath),
                    ColorIconPath = achievement?.UnlockedIconPath,
                    Previous = 25,
                    Current = 50,
                    Total = 100
                });
        }

        private void SanHdrProbe_Click(object sender, RoutedEventArgs e)
        {
            var localSettings = SanLocalSettings;
            if (localSettings == null)
            {
                return;
            }

            if (!localSettings.UseOfficialSanTemplate)
            {
                ShowSanMessage("Turn on the official SAN template first.");
                return;
            }

            try
            {
                var publisher = new PlayniteAchievements.Services.NotificationPublisher(_plugin?.PlayniteApi, _settingsViewModel?.Settings, _logger);
                if (!publisher.ShowHdrProbe(localSettings, GetSelectedNotificationPreviewGame()))
                {
                    ShowSanMessage("The probe needs a .san theme on the Default tab (or any tab it falls back to).");
                }
            }
            catch (Exception ex)
            {
                ShowSanMessage("Could not show the HDR probe: " + ex.Message);
            }
        }

        // ---- Quick starts: a bundled theme family assigned to the tiers in one click ----

        private void SanQuickStart_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as FrameworkElement;
            var menu = new ContextMenu { PlacementTarget = button };
            var available = new HashSet<string>(
                SanThemeLibrary.List(SanUserData).Where(t => t.BuiltIn)
                    .Select(t => System.IO.Path.GetFileNameWithoutExtension(t.Path)),
                StringComparer.OrdinalIgnoreCase);

            foreach (var quick in SanQuickStarts.All().Where(q => q.Files.Values.All(f => available.Contains(f))))
            {
                var chosen = quick;
                var item = new MenuItem { Header = chosen.Name };
                item.Click += (s, args) => ApplySanQuickStart(chosen);
                menu.Items.Add(item);
            }

            menu.IsOpen = true;
        }

        private void ApplySanQuickStart(SanQuickStart quick)
        {
            var settings = SanLocalSettings;
            if (settings == null)
            {
                return;
            }

            try
            {
                var themes = SanThemeLibrary.List(SanUserData).Where(t => t.BuiltIn)
                    .ToDictionary(t => System.IO.Path.GetFileNameWithoutExtension(t.Path), StringComparer.OrdinalIgnoreCase);
                foreach (var pair in quick.Files)
                {
                    var profile = settings.OfficialSanProfiles?.Get(pair.Key);
                    if (profile != null && themes.TryGetValue(pair.Value, out var theme))
                    {
                        profile.Primary.ThemePath = SanThemeLibrary.Use(theme, SanUserData);
                    }
                }
            }
            catch (Exception ex)
            {
                ShowSanMessage("Could not apply '" + quick.Name + "': " + ex.Message);
            }
        }
    }

    /// <summary>A bundled theme family laid out over the tiers: profile key -> theme file name.</summary>
    internal sealed class SanQuickStart
    {
        public string Name { get; set; }
        public Dictionary<string, string> Files { get; set; }
    }

    internal static class SanQuickStarts
    {
        public static IEnumerable<SanQuickStart> All()
        {
            // The Main / Rare / Plat variants of a family: Main for the lower tiers, Rare for the top ones,
            // Plat for the capstone and 100% completion. Both the rarity tabs and the trophy tabs are filled.
            foreach (var family in new[] { "Aether", "Default", "Epic", "Epic_art", "Notch", "PS5", "Prism", "Xbox" })
            {
                var label = family.Replace('_', ' ');
                var rare = family == "Aether" ? family + "_rare" : family + "_rare";
                var top = family == "Aether" ? "Aether_ultrarare" : rare;
                yield return new SanQuickStart
                {
                    Name = label + " (all tiers)",
                    Files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["default"] = family + "_main",
                        ["common"] = family + "_main",
                        ["uncommon"] = family + "_main",
                        ["rare"] = rare,
                        ["ultrarare"] = top,
                        ["bronze"] = family + "_main",
                        ["silver"] = family + "_main",
                        ["gold"] = rare,
                        ["capstone"] = family + "_plat",
                        ["completion"] = family + "_plat"
                    }
                };
            }

            yield return new SanQuickStart
            {
                Name = "PS5 Glass (custom)",
                Files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["default"] = "PS5_Style_Bronze_Glass",
                    ["common"] = "PS5_Style_Bronze_Glass",
                    ["uncommon"] = "PS5_Style_Silver_Glass",
                    ["rare"] = "PS5_Style_Gold_Glass",
                    ["ultrarare"] = "PS5_Style_Sapphire_Glass",
                    ["bronze"] = "PS5_Style_Bronze_Glass",
                    ["silver"] = "PS5_Style_Silver_Glass",
                    ["gold"] = "PS5_Style_Gold_Glass",
                    ["capstone"] = "PS5_capstone_Platinum_Glass",
                    ["completion"] = "PS5_Style_Platinum_1__Glass"
                }
            };
        }
    }
}
