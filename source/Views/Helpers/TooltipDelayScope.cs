using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace PlayniteAchievements.Views.Helpers
{
    /// <summary>
    /// Opt-in tooltip delay for everything under one root element.
    ///
    /// WPF's ToolTipService delay properties (InitialShowDelay, BetweenShowDelay) do not inherit, and
    /// the service reads them from the tooltip's owner element only, so setting them on a parent
    /// does nothing. Instead this watches the pointer under the root (tunnelling, so it runs before
    /// the service decides what to show), finds the nearest tooltip owner the way the service does,
    /// and sets the delays on that owner. BetweenShowDelay 0 is what stops a sweep over many rows
    /// from opening a tooltip on every row it crosses.
    ///
    /// Controls that draw their own tooltip (the progress icon strip) read
    /// <see cref="DelayMillisecondsProperty"/>, which does inherit, to honour the same delay.
    /// </summary>
    internal sealed class TooltipDelayScope
    {
        public static readonly DependencyProperty DelayMillisecondsProperty =
            DependencyProperty.RegisterAttached(
                "DelayMilliseconds",
                typeof(int),
                typeof(TooltipDelayScope),
                new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.Inherits));

        public static int GetDelayMilliseconds(DependencyObject element) =>
            (int)element.GetValue(DelayMillisecondsProperty);

        private readonly FrameworkElement _root;
        private readonly List<WeakReference> _touched = new List<WeakReference>();
        private readonly HashSet<DependencyObject> _touchedSet = new HashSet<DependencyObject>();
        private bool _attached;
        private int _delayMs;

        public TooltipDelayScope(FrameworkElement root)
        {
            _root = root ?? throw new ArgumentNullException(nameof(root));
        }

        /// <summary>Turns the delay on (milliseconds above 0) or off, and applies it to what was already touched.</summary>
        public void Apply(bool enabled, int delayMilliseconds)
        {
            if (enabled && delayMilliseconds > 0)
            {
                _delayMs = delayMilliseconds;
                _root.SetValue(DelayMillisecondsProperty, delayMilliseconds);
                if (!_attached)
                {
                    _root.AddHandler(UIElement.PreviewMouseMoveEvent, new MouseEventHandler(OnPreviewMouseMove), true);
                    _attached = true;
                }

                foreach (var weak in _touched)
                {
                    if (weak.Target is DependencyObject owner)
                    {
                        SetOwnerDelays(owner);
                    }
                }

                return;
            }

            _delayMs = 0;
            _root.ClearValue(DelayMillisecondsProperty);
            if (_attached)
            {
                _root.RemoveHandler(UIElement.PreviewMouseMoveEvent, new MouseEventHandler(OnPreviewMouseMove));
                _attached = false;
            }

            foreach (var weak in _touched)
            {
                if (weak.Target is DependencyObject owner)
                {
                    owner.ClearValue(ToolTipService.InitialShowDelayProperty);
                    owner.ClearValue(ToolTipService.BetweenShowDelayProperty);
                }
            }

            _touched.Clear();
            _touchedSet.Clear();
        }

        private void OnPreviewMouseMove(object sender, MouseEventArgs e)
        {
            var owner = FindOwner(e.OriginalSource as DependencyObject);
            if (owner == null)
            {
                return;
            }

            if (ToolTipService.GetInitialShowDelay(owner) == _delayMs &&
                ToolTipService.GetBetweenShowDelay(owner) == 0)
            {
                return;
            }

            if (!_touchedSet.Contains(owner))
            {
                // An owner that carries its own explicit delay keeps it.
                if (DependencyPropertyHelper.GetValueSource(owner, ToolTipService.InitialShowDelayProperty).BaseValueSource != BaseValueSource.Default)
                {
                    return;
                }

                _touchedSet.Add(owner);
                _touched.Add(new WeakReference(owner));
                if (_touched.Count > 4096)
                {
                    Prune();
                }
            }

            SetOwnerDelays(owner);
        }

        private void SetOwnerDelays(DependencyObject owner)
        {
            ToolTipService.SetInitialShowDelay(owner, _delayMs);
            ToolTipService.SetBetweenShowDelay(owner, 0);
        }

        private void Prune()
        {
            _touched.RemoveAll(w => !w.IsAlive);
            _touchedSet.Clear();
            foreach (var weak in _touched)
            {
                if (weak.Target is DependencyObject alive)
                {
                    _touchedSet.Add(alive);
                }
            }
        }

        // The nearest element at or above the pointer that has a tooltip, stopping at the root.
        private DependencyObject FindOwner(DependencyObject start)
        {
            for (var current = start; current != null; current = GetParent(current))
            {
                if (ToolTipService.GetToolTip(current) != null && ToolTipService.GetIsEnabled(current))
                {
                    return current;
                }

                if (ReferenceEquals(current, _root))
                {
                    break;
                }
            }

            return null;
        }

        private static DependencyObject GetParent(DependencyObject element)
        {
            if (element is Visual || element is Visual3D)
            {
                return VisualTreeHelper.GetParent(element);
            }

            if (element is ContentElement contentElement)
            {
                return ContentOperations.GetParent(contentElement) ?? LogicalTreeHelper.GetParent(element);
            }

            return LogicalTreeHelper.GetParent(element);
        }
    }
}
