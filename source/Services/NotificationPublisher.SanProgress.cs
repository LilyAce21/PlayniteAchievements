using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Wpf;
using Newtonsoft.Json.Linq;
using Playnite.SDK.Models;
using PlayniteAchievements.Providers.Local;
using ForkLog = PlayniteAchievements.Services.Logging.ForkLogger;

namespace PlayniteAchievements.Services
{
    /// <summary>What a progress card says about one still-locked achievement.</summary>
    public sealed class SanProgressInfo
    {
        public string Title { get; set; }
        public string IconPath { get; set; }
        /// <summary>The unlocked art, read for its colour only and never shown.</summary>
        public string ColorIconPath { get; set; }
        public int Previous { get; set; }
        public int Current { get; set; }
        public int Total { get; set; }
    }

    public partial class NotificationPublisher
    {
        // Progress cards show one at a time, each waiting for the one before it.
        private static readonly Queue<Action> _sanProgressQueue = new Queue<Action>();
        private static bool _sanProgressShowing;

        public bool ShowOfficialSanProgress(LocalSettings settings, Game game, SanProgressInfo info)
        {
            var host = Path.Combine(GetPluginAssemblyDirectory(), "Resources", "Tools", "OfficialSan", "san-progress.html");
            if (settings == null || info == null || info.Total <= 0 || !File.Exists(host))
            {
                return false;
            }

            RunOnUiThread(() =>
            {
                // A burst of counters is not worth minutes of cards.
                if (_sanProgressQueue.Count < 5)
                {
                    _sanProgressQueue.Enqueue(() => OpenSanProgress(host, settings, game, info));
                }

                NextSanProgress();
            });
            return true;
        }

        /// <summary>
        /// The art a progress card may show: the achievement's own locked art, else the hidden cover.
        /// The unlocked art is never shown, not even grayed, since it can give things away.
        /// </summary>
        public string SanProgressIcon(bool useCover, string lockedIcon, string unlockedIcon)
        {
            var ownLockedArt = !string.IsNullOrWhiteSpace(lockedIcon) &&
                !lockedIcon.StartsWith("pack:", StringComparison.OrdinalIgnoreCase) &&
                !lockedIcon.StartsWith("gray:", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(lockedIcon, unlockedIcon, StringComparison.OrdinalIgnoreCase);
            if (!useCover && ownLockedArt)
            {
                return lockedIcon;
            }

            // The user's own hidden cover from Playnite Achievements, else the built-in one.
            var custom = Models.Achievements.AchievementIconResolver.HiddenFallbackPathAccessor?.Invoke();
            return !string.IsNullOrWhiteSpace(custom) && File.Exists(custom)
                ? custom
                : Path.Combine(GetPluginAssemblyDirectory(), "Resources", "Tools", "OfficialSan", "runtime", "img", "pa_hidden.png");
        }

        // A local file goes in as data, so the page may read its pixels.
        private static string SanProgressColorSource(string path)
        {
            try
            {
                return !string.IsNullOrWhiteSpace(path) && File.Exists(path)
                    ? "data:image/png;base64," + Convert.ToBase64String(File.ReadAllBytes(path))
                    : path ?? string.Empty;
            }
            catch (IOException)
            {
                return string.Empty;
            }
            catch (UnauthorizedAccessException)
            {
                return string.Empty;
            }
        }

        private static void NextSanProgress()
        {
            if (_sanProgressShowing || _sanProgressQueue.Count == 0)
            {
                return;
            }

            _sanProgressShowing = true;
            _sanProgressQueue.Dequeue()();
        }

        private void OpenSanProgress(string host, LocalSettings settings, Game game, SanProgressInfo info)
        {
            Window window = null;
            try
            {
                var scale = settings.OfficialSanProgressSize / 100.0;
                var width = Math.Round(380 * scale);
                var height = Math.Round(width * 0.27);
                var seconds = settings.OfficialSanProgressSeconds;
                var background = ResolveAetherHeader(settings.OfficialSanProgressBackgroundSource, game,
                    ResolveGameImagePath(game?.BackgroundImage ?? game?.CoverImage));
                var data = new JObject
                {
                    ["title"] = info.Title ?? string.Empty,
                    ["icon"] = info.IconPath ?? string.Empty,
                    ["previous"] = info.Previous,
                    ["current"] = info.Current,
                    ["total"] = info.Total,
                    ["seconds"] = seconds,
                    ["colorIcon"] = SanProgressColorSource(info.ColorIconPath),
                    ["background"] = background ?? string.Empty,
                    ["accent"] = SanProgressAccent(background)
                };

                var webView = new WebView2 { DefaultBackgroundColor = System.Drawing.Color.Transparent };
                window = CreateSanOverlayWindow(webView, width, height);
                var area = settings.OfficialSanShowOnActiveGameMonitor
                    ? GetForegroundMonitorWorkArea(out _)
                    : SystemParameters.WorkArea;
                var position = settings.OfficialSanProgressPosition;
                var margin = Math.Round(12 * scale);
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Left = position.EndsWith("Left", StringComparison.Ordinal) ? area.Left + margin
                    : position.EndsWith("Center", StringComparison.Ordinal) ? area.Left + (area.Width - width) / 2
                    : area.Right - width - margin;
                window.Top = position.StartsWith("Top", StringComparison.Ordinal)
                    ? area.Top + margin
                    : area.Bottom - height - margin;

                var closeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds + 0.1) };
                var opened = window;
                closeTimer.Tick += (_, __) => opened.Close();
                window.Closed += (_, __) =>
                {
                    closeTimer.Stop();
                    webView.Dispose();
                    _sanProgressShowing = false;
                    NextSanProgress();
                };
                AttachOverlayTopmostGuard(window, settings.EnableOverlayDebugLogging);
                window.Loaded += async (_, __) =>
                {
                    try
                    {
                        // Closes the window even if the page never loads, so the queue cannot stall.
                        closeTimer.Interval = TimeSpan.FromSeconds(seconds + 10);
                        closeTimer.Start();
                        var environment = await GetSanWebView2EnvironmentAsync();
                        await webView.EnsureCoreWebView2Async(environment);
                        webView.CoreWebView2.NavigationCompleted += async (s, e) =>
                        {
                            try
                            {
                                await webView.ExecuteScriptAsync("window.paProgress(" + data.ToString(Newtonsoft.Json.Formatting.None) + ")");
                                closeTimer.Stop();
                                closeTimer.Interval = TimeSpan.FromSeconds(seconds + 0.1);
                                closeTimer.Start();
                            }
                            catch (Exception ex)
                            {
                                ForkLog.Wrap(_logger)?.Debug(ex, "[OfficialSan] The progress card could not be filled.");
                                opened.Close();
                            }
                        };
                        webView.CoreWebView2.Navigate(new Uri(host).AbsoluteUri);
                    }
                    catch (Exception ex)
                    {
                        ForkLog.Wrap(_logger)?.Warn(ex, "[OfficialSan] The progress card failed to load.");
                        opened.Close();
                    }
                };
                window.Show();
            }
            catch (Exception ex)
            {
                ForkLog.Wrap(_logger)?.Warn(ex, "[OfficialSan] The progress card failed.");
                try { window?.Close(); } catch { }
                _sanProgressShowing = false;
            }
        }

        /// <summary>The most vivid colour in the game's art, as "r, g, b", lifted to read on a dark card.</summary>
        private static string SanProgressAccent(string path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    return string.Empty;
                }

                using (var source = System.Drawing.Image.FromFile(path))
                using (var small = new Bitmap(source, 24, 24))
                {
                    var best = System.Drawing.Color.Empty;
                    var bestScore = 0.0;
                    for (var x = 0; x < small.Width; x++)
                    {
                        for (var y = 0; y < small.Height; y++)
                        {
                            var color = small.GetPixel(x, y);
                            var light = color.GetBrightness();
                            if (color.A < 180 || light < 0.3f || light > 0.85f || color.GetSaturation() < 0.3f)
                            {
                                continue;
                            }

                            var score = color.GetSaturation() * (1 - Math.Abs(light - 0.6));
                            if (score > bestScore)
                            {
                                bestScore = score;
                                best = color;
                            }
                        }
                    }

                    return best.IsEmpty ? string.Empty : $"{best.R}, {best.G}, {best.B}";
                }
            }
            catch
            {
                return string.Empty;
            }
        }
    }
}
