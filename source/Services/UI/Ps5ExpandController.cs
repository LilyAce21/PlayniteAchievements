using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace PlayniteAchievements.Services.UI
{
    /// <summary>
    /// The native half of the PS5 click-to-expand card. The page (san-host.html) draws the card and posts
    /// "ps5|expand|x|y|w|h" and "ps5|close"; this resizes the notification window over the banner, keeps the
    /// notification from timing out while the card is open, closes it on request, and owns the global
    /// Shift+Tab shortcut that toggles the card. It replaces the Electron IPC the original SAN theme patch used.
    /// </summary>
    internal sealed class Ps5ExpandController : IDisposable
    {
        private const int WmHotkey = 0x0312;
        private const uint ModShift = 0x0004;
        private const uint VkTab = 0x09;
        private const double CardAspect = 0.7896;
        private static int _nextHotkeyId = 0x5350;

        private readonly Window _window;
        private readonly Action<string> _runScript;
        private readonly Action _holdOpen;
        private readonly Action<string> _log;
        private HwndSource _source;
        private int _hotkeyId;
        private bool _hotkeyRegistered;
        private Rect _originalBounds;
        private bool _expanded;
        private bool _disposed;

        public Ps5ExpandController(Window window, Action<string> runScript, Action holdOpen, Action<string> log)
        {
            _window = window;
            _runScript = runScript;
            _holdOpen = holdOpen;
            _log = log;
        }

        public static bool IsMessage(string message)
        {
            return message != null && message.StartsWith("ps5|", StringComparison.Ordinal);
        }

        /// <summary>Registers Shift+Tab for this card. Call once the window exists (when it starts playing).</summary>
        public void RegisterShortcut()
        {
            if (_hotkeyRegistered || _disposed)
            {
                return;
            }

            try
            {
                var handle = new WindowInteropHelper(_window).Handle;
                if (handle == IntPtr.Zero)
                {
                    return;
                }

                _source = HwndSource.FromHwnd(handle);
                _source?.AddHook(WndProc);
                _hotkeyId = _nextHotkeyId++;
                _hotkeyRegistered = RegisterHotKey(handle, _hotkeyId, ModShift, VkTab);
                if (!_hotkeyRegistered)
                {
                    _log?.Invoke("Shift+Tab is taken by another program; click the card to expand it.");
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke("Could not register Shift+Tab: " + ex.Message);
            }
        }

        public void HandleMessage(string message)
        {
            if (_disposed || !IsMessage(message))
            {
                return;
            }

            var parts = message.Split('|');
            if (parts.Length >= 2 && parts[1] == "close")
            {
                _window.Dispatcher.BeginInvoke(new Action(() =>
                {
                    Restore();
                    try { _window.Close(); } catch { }
                }));
                return;
            }

            if (parts.Length >= 6 && parts[1] == "expand")
            {
                double x, y, w, h;
                var ok = TryNumber(parts[2], out x) & TryNumber(parts[3], out y) &
                         TryNumber(parts[4], out w) & TryNumber(parts[5], out h);
                _window.Dispatcher.BeginInvoke(new Action(() => Expand(ok ? w : 0, ok ? x : 0, ok ? y : 0)));
            }
        }

        private static bool TryNumber(string text, out double value)
        {
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        private void Expand(double bannerWidth, double bannerX, double bannerY)
        {
            try
            {
                // The notification must not time out while the card is open.
                _holdOpen?.Invoke();

                if (!_expanded)
                {
                    _originalBounds = new Rect(_window.Left, _window.Top, _window.Width, _window.Height);
                    _expanded = true;
                }

                var width = bannerWidth > 0 ? bannerWidth : _originalBounds.Width;
                var left = _originalBounds.Left + (bannerWidth > 0 ? bannerX : 0);
                var top = _originalBounds.Top + (bannerWidth > 0 ? bannerY : 0);
                var height = Math.Round(width * CardAspect);

                // Keep the card on screen, growing down from the banner's top edge.
                var screen = new Rect(
                    SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                    SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
                width = Math.Max(160, Math.Min(width, screen.Width));
                if (left + width > screen.Right) left = Math.Max(screen.Left, screen.Right - width);
                if (left < screen.Left) left = screen.Left;
                top = Math.Max(screen.Top, Math.Min(top, screen.Bottom - height));

                _window.Left = left;
                _window.Top = top;
                _window.Width = width;
                _window.Height = height;
            }
            catch (Exception ex)
            {
                _log?.Invoke("Could not expand the card: " + ex.Message);
            }
        }

        private void Restore()
        {
            if (!_expanded)
            {
                return;
            }

            _expanded = false;
            try
            {
                _window.Left = _originalBounds.Left;
                _window.Top = _originalBounds.Top;
                _window.Width = _originalBounds.Width;
                _window.Height = _originalBounds.Height;
            }
            catch { }
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WmHotkey && wParam.ToInt32() == _hotkeyId)
            {
                handled = true;
                try { _runScript?.Invoke("window.__paPs5Toggle && window.__paPs5Toggle();"); } catch { }
            }

            return IntPtr.Zero;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                if (_hotkeyRegistered)
                {
                    var handle = new WindowInteropHelper(_window).Handle;
                    if (handle != IntPtr.Zero)
                    {
                        UnregisterHotKey(handle, _hotkeyId);
                    }
                }

                _source?.RemoveHook(WndProc);
            }
            catch { }
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    }
}
