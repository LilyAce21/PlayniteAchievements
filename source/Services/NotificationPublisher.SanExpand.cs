using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Wpf;
using Newtonsoft.Json.Linq;
using PlayniteAchievements.Models.Settings;
using ForkLog = PlayniteAchievements.Services.Logging.ForkLogger;
using PlayniteAchievements.Services.UI.Controller;

namespace PlayniteAchievements.Services
{
    public partial class NotificationPublisher
    {
        [DllImport("user32.dll", EntryPoint = "GetAsyncKeyState")]
        private static extern short SanExpandKeyState(int key);

        private DispatcherTimer _sanExpandWatch;
        private ControllerStateReader _sanExpandReader;

        /// <summary>
        /// The PS5 theme's expanded card: Shift+Tab, or Guide+B on a controller, opens it while the
        /// notification is on screen, and the same again closes it. The keys are only watched, never
        /// taken from the game, and only until this card goes away.
        /// </summary>
        private void WatchSanExpand(Window window, WebView2 webView, string position, Action holdOpen)
        {
            _sanExpandWatch?.Stop();

            // One reader for the session: it remembers which controller slots are empty.
            var reader = _sanExpandReader ?? (_sanExpandReader = new ControllerStateReader(_logger));
            var pads = new List<ControllerDeviceState>();
            var wasDown = true; // a chord already held when the card appears does not count
            var expanded = false;
            var watch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
            _sanExpandWatch = watch;
            window.Closed += (_, __) => watch.Stop();

            watch.Tick += async (_, __) =>
            {
                try
                {
                    // VK_SHIFT and VK_TAB.
                    var keyboard = (SanExpandKeyState(0x10) & 0x8000) != 0 && (SanExpandKeyState(0x09) & 0x8000) != 0;
                    pads.Clear();
                    reader.ReadXInputOnly(pads);
                    var chord = ControllerHotkeyGesture.XInputGuide | ControllerHotkeyGesture.XInputB;
                    var controller = pads.Any(p => p.Source == ControllerHotkeySource.XInput && (p.Buttons & chord) == chord);

                    var down = keyboard || controller;
                    var pressed = down && !wasDown;
                    wasDown = down;
                    if (!pressed)
                    {
                        return;
                    }

                    if (expanded)
                    {
                        watch.Stop();
                        window.Close();
                        return;
                    }

                    expanded = true;
                    holdOpen();
                    var result = await webView.ExecuteScriptAsync(
                        "window.paPs5Expand && window.paPs5Expand(" + (controller ? "true" : "false") + ")");
                    var rect = string.IsNullOrEmpty(result) || result == "null" ? null : JObject.Parse(result);
                    if (rect == null)
                    {
                        return;
                    }

                    // The card takes the banner's place and width; it grows away from the screen edge.
                    var x = rect.Value<double>("x");
                    var y = rect.Value<double>("y");
                    var width = rect.Value<double>("w");
                    var bannerHeight = rect.Value<double>("h");
                    var height = Math.Round(width * 0.7896);
                    var left = window.Left + x;
                    var top = (position ?? string.Empty).StartsWith("bottom", StringComparison.OrdinalIgnoreCase)
                        ? window.Top + y + bannerHeight - height
                        : window.Top + y;
                    window.Width = width;
                    window.Height = height;
                    window.Left = left;
                    window.Top = top;
                }
                catch (Exception ex)
                {
                    watch.Stop();
                    ForkLog.Wrap(_logger)?.Debug(ex, "[OfficialSan] The PS5 expanded card failed.");
                }
            };
            watch.Start();
        }
    }
}
