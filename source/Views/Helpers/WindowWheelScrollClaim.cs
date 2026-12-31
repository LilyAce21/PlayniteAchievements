using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace PlayniteAchievements.Views.Helpers
{
    /// <summary>The axis a claim scrolls first.</summary>
    public enum WheelScrollAxis
    {
        /// <summary>Scroll vertically; ignore the wheel when there is no vertical room.</summary>
        Vertical,

        /// <summary>Scroll horizontally where there is horizontal room, vertically otherwise.</summary>
        PreferHorizontal,
    }

    /// <summary>
    /// Scrolls a hosted control's own viewport on the wheel by claiming the event at the window,
    /// ahead of anything sitting between the window and the control.
    /// </summary>
    /// <remarks>
    /// A Playnite theme may handle the tunnelling PreviewMouseWheel at its page level to scroll the
    /// details view. That leaves a hosted control's scroll viewer with nothing to react to: the page
    /// moves and the control stays where it is, however much it has left to scroll. Tunnelling runs
    /// root to leaf, so no handler inside the control can get there first; a handler on the window
    /// can. The claim is scoped to events raised inside the owner, so everything else keeps the
    /// wheel it would otherwise have had.
    ///
    /// A surface that can scroll keeps the wheel even once it reaches an end, so running out of
    /// list stops the scroll rather than carrying it on into the page. A surface whose content
    /// already fits claims nothing, so the page scrolls as it always did.
    /// </remarks>
    internal sealed class WindowWheelScrollClaim
    {
        /// <summary>Wheel notches are 120; a third of that is close to WPF's own three-line step.</summary>
        private const double WheelDeltaDivisor = 3.0;

        private readonly FrameworkElement _owner;
        private readonly WheelScrollAxis _axis;
        private Window _window;

        public WindowWheelScrollClaim(FrameworkElement owner, WheelScrollAxis axis)
        {
            _owner = owner ?? throw new ArgumentNullException(nameof(owner));
            _axis = axis;
        }

        /// <summary>
        /// Registers the hook. Safe to call again without an intervening <see cref="Detach"/>:
        /// Loaded can fire more than once, and RemoveHandler drops one registration per call, so
        /// an unguarded attach would strand a copy on the window that nothing can take off again.
        /// </summary>
        public void Attach()
        {
            if (_window != null)
            {
                return;
            }

            _window = Window.GetWindow(_owner);
            _window?.AddHandler(
                UIElement.PreviewMouseWheelEvent,
                new MouseWheelEventHandler(OnWindowPreviewMouseWheel));

            RevealOwner();
        }

        /// <summary>
        /// For opted-in hosts: when the control appears (its tab is opened), scroll the page so the
        /// whole control is in view. Runs once layout has settled, and again shortly after because
        /// the list grows when its rows arrive.
        /// </summary>
        private void RevealOwner()
        {
            if (!(_owner.Parent is FrameworkElement host) || host.Uid != PageScrollFirstUid)
            {
                return;
            }

            _owner.Dispatcher.BeginInvoke(new Action(ScrollOwnerIntoView), DispatcherPriority.ContextIdle);

            var timer = new DispatcherTimer(DispatcherPriority.Background, _owner.Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(250)
            };
            timer.Tick += (sender, args) =>
            {
                timer.Stop();
                ScrollOwnerIntoView();
            };
            timer.Start();
        }

        private void ScrollOwnerIntoView()
        {
            var page = _owner.IsVisible ? FindPageScrollViewer() : null;
            if (page == null)
            {
                return;
            }

            // Far enough to show the bottom edge, but never past the top edge.
            var top = _owner.TransformToAncestor(page).Transform(new Point(0, 0)).Y;
            var move = Math.Min(top, top + _owner.ActualHeight - page.ViewportHeight);
            if (move > 0)
            {
                page.ScrollToVerticalOffset(page.VerticalOffset + move);
            }
        }

        public void Detach()
        {
            _window?.RemoveHandler(
                UIElement.PreviewMouseWheelEvent,
                new MouseWheelEventHandler(OnWindowPreviewMouseWheel));
            _window = null;
        }

        private void OnWindowPreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (e.Delta == 0 || !_owner.IsLoaded)
            {
                return;
            }

            var scrollViewer = ResolveScrollViewer(e.OriginalSource as DependencyObject);
            if (scrollViewer == null)
            {
                return;
            }

            // Claimed whether or not there is room left in the wheel's direction: ScrollTo* clamps,
            // so an end simply stops rather than spilling the rest of the turn into the page.
            if (_axis == WheelScrollAxis.PreferHorizontal && scrollViewer.ScrollableWidth > 0)
            {
                e.Handled = true;
                scrollViewer.ScrollToHorizontalOffset(
                    scrollViewer.HorizontalOffset - (e.Delta / WheelDeltaDivisor));
                return;
            }

            if (TryScrollPageFirst(scrollViewer, e))
            {
                return;
            }

            if (scrollViewer.ScrollableHeight > 0)
            {
                e.Handled = true;
                scrollViewer.ScrollToVerticalOffset(
                    scrollViewer.VerticalOffset - (e.Delta / WheelDeltaDivisor));
            }
        }

        /// <summary>A theme sets this as the Uid of the hosting element to opt in.</summary>
        private const string PageScrollFirstUid = "PlayAch.PageScrollFirst";

        /// <summary>
        /// For opted-in hosts: scrolling down moves the surrounding page until it ends, then the list.
        /// Scrolling up moves the list to its top, then the page.
        /// </summary>
        private bool TryScrollPageFirst(ScrollViewer list, MouseWheelEventArgs e)
        {
            if (!(_owner.Parent is FrameworkElement host) || host.Uid != PageScrollFirstUid)
            {
                return false;
            }

            var page = FindPageScrollViewer();
            if (page == null)
            {
                return false;
            }

            var pageHasRoom = e.Delta < 0
                ? page.VerticalOffset < page.ScrollableHeight - 0.5
                : list.VerticalOffset <= 0 && page.VerticalOffset > 0;
            if (!pageHasRoom)
            {
                return false;
            }

            e.Handled = true;
            page.ScrollToVerticalOffset(page.VerticalOffset - (e.Delta / WheelDeltaDivisor));
            return true;
        }

        private ScrollViewer FindPageScrollViewer()
        {
            var current = VisualTreeHelper.GetParent(_owner);
            while (current != null)
            {
                if (current is ScrollViewer viewer && viewer.ScrollableHeight > 0)
                {
                    return viewer;
                }

                current = VisualTreeHelper.GetParent(current);
            }

            return null;
        }

        /// <summary>
        /// The scroll viewer nearest the event's source, searched from the source upward and
        /// stopping at the owner. Taken from the source rather than from the owner downward
        /// because the owner may host several scrolling surfaces, and the one under the pointer
        /// is the one the wheel belongs to. Returns null for an event raised outside the owner,
        /// which is what keeps this hook off the rest of the window.
        /// </summary>
        private ScrollViewer ResolveScrollViewer(DependencyObject source)
        {
            ScrollViewer found = null;
            while (source != null)
            {
                if (found == null && source is ScrollViewer scrollViewer)
                {
                    found = scrollViewer;
                }

                if (ReferenceEquals(source, _owner))
                {
                    return found;
                }

                source = source is Visual
                    ? VisualTreeHelper.GetParent(source)
                    : (source as FrameworkContentElement)?.Parent;
            }

            return null;
        }
    }
}
