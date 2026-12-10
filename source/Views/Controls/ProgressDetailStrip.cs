using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PlayniteAchievements.Views.Helpers;
using System.Windows.Media.Effects;
using Playnite.SDK;
using PlayniteAchievements.Common;
using PlayniteAchievements.Models.Achievements;
using PlayniteAchievements.Models.Settings;
using PlayniteAchievements.Providers;
using PlayniteAchievements.Services.Achievements;
using PlayniteAchievements.ViewModels.Items;
using PlayniteAchievements.Views.Converters;

namespace PlayniteAchievements.Views.Controls
{
    /// <summary>
    /// The detail row under a game's progress bar (rarity tiers, trophy grades, or points), drawn
    /// as one element.
    /// </summary>
    /// <remarks>
    /// <see cref="DetailOrder"/> lists the enabled styles in priority order; the row shows the
    /// first <see cref="ShownCount"/> of them the game has data for, left to right in that order.
    /// When the space is too narrow for all of them, trailing groups are dropped whole; the first
    /// group always draws.
    ///
    /// The element-per-badge template cost about 45 elements per row: eight StackPanels, eight
    /// Images each carrying its own shadow effect, eight TextBlocks with a per-tier color
    /// trigger, and a tooltip on each. With a dozen rows on screen that was the heaviest part of
    /// realizing a game summaries row and most of the render tick after it (one effect surface
    /// per badge). This draws the same icons and counts in OnRender with a single shadow surface
    /// for the icons, resolves its brushes, glyph images, and typeface from the same resource
    /// keys the old styles used, and serves the per-badge tooltips itself.
    /// The DataContext is the row's <see cref="GameSummaryItem"/>.
    /// </remarks>
    public sealed class ProgressDetailStrip : FrameworkElement
    {
        // From the retired styles: item margin 4,0; count text margin 3,0,0,0; icon Icon.Tiny.
        private const double ItemSideMargin = 4;
        private const double TextGap = 3;
        private const double DefaultIconSize = 18;
        private const double DefaultFontSize = 12;
        // Extra space between style groups, on top of the item margins.
        private const double GroupGap = 6;

        // Rarity and trophy entries name resource keys; the points entry resolves its icon,
        // color and tooltip from the row's points family instead.
        private sealed class DetailSpec
        {
            public string ImageKey;
            public string BrushKey;
            public string TooltipKey;
            public Func<GameSummaryItem, ImageSource> Image;
            public Func<GameSummaryItem, Brush> Brush;
            public Func<GameSummaryItem, string> Tooltip;
            public Func<GameSummaryItem, int> Count;
            // Hidden when the finish badge shows this entry instead, so it appears once.
            public CompletionBadgeKind? ShownByBadge;
            public bool ShowZero;
        }

        // Descending rarity, the order the right-aligned footer shows; Reversed flips it.
        private static readonly DetailSpec[] RaritySpecs =
        {
            new DetailSpec { ImageKey = "BadgeRarityUltraRare", BrushKey = "PlayAch.Brush.Rarity.UltraRare", TooltipKey = "LOCPlayAch_Rarity_UltraRare", Count = item => item.UltraRareCount },
            new DetailSpec { ImageKey = "BadgeRarityRare", BrushKey = "PlayAch.Brush.Rarity.Rare", TooltipKey = "LOCPlayAch_Rarity_Rare", Count = item => item.RareCount },
            new DetailSpec { ImageKey = "BadgeRarityUncommon", BrushKey = "PlayAch.Brush.Rarity.Uncommon", TooltipKey = "LOCPlayAch_Rarity_Uncommon", Count = item => item.UncommonCount },
            new DetailSpec { ImageKey = "BadgeRarityCommon", BrushKey = "PlayAch.Brush.Rarity.Common", TooltipKey = "LOCPlayAch_Rarity_Common", Count = item => item.CommonCount }
        };

        private static readonly DetailSpec[] TrophySpecs =
        {
            new DetailSpec { ImageKey = "TrophyPlatinum", BrushKey = "PlayAch.Brush.Trophy.Platinum", TooltipKey = "LOCPlayAch_Trophy_Platinum", Count = item => item.TrophyPlatinumCount, ShownByBadge = CompletionBadgeKind.Platinum },
            new DetailSpec { ImageKey = "TrophyGold", BrushKey = "PlayAch.Brush.Trophy.Gold", TooltipKey = "LOCPlayAch_Trophy_Gold", Count = item => item.TrophyGoldCount },
            new DetailSpec { ImageKey = "TrophySilver", BrushKey = "PlayAch.Brush.Trophy.Silver", TooltipKey = "LOCPlayAch_Trophy_Silver", Count = item => item.TrophySilverCount },
            new DetailSpec { ImageKey = "TrophyBronze", BrushKey = "PlayAch.Brush.Trophy.Bronze", TooltipKey = "LOCPlayAch_Trophy_Bronze", Count = item => item.TrophyBronzeCount }
        };

        // Earned points, shown even at zero so a game with points never drops to an empty row
        // before its first unlock.
        private static readonly DetailSpec[] PointsSpecs =
        {
            new DetailSpec
            {
                Image = item => BuildPointsIcon(item.PointsFamily),
                Brush = item => GetPointsBrush(item.PointsFamily),
                Tooltip = item => PointsFamilyNames.GetLabel(item.PointsFamily),
                Count = item => item.PlatformScorePoints,
                ShowZero = true
            }
        };

        private static readonly Dictionary<string, Brush> PointsBrushes =
            new Dictionary<string, Brush>(StringComparer.OrdinalIgnoreCase);

        private struct DetailLayout
        {
            public DetailSpec Spec;
            public FormattedText Text;
            public ImageSource Image;
            public int Group;
            public double Left;
            public double Width;
        }

        public static readonly DependencyProperty DetailOrderProperty =
            DependencyProperty.Register(
                nameof(DetailOrder),
                typeof(IReadOnlyList<ProgressDetailStyle>),
                typeof(ProgressDetailStrip),
                new FrameworkPropertyMetadata(
                    null,
                    FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

        /// <summary>The enabled detail styles in priority order; the first ones the game has data for are shown.</summary>
        public IReadOnlyList<ProgressDetailStyle> DetailOrder
        {
            get => (IReadOnlyList<ProgressDetailStyle>)GetValue(DetailOrderProperty);
            set => SetValue(DetailOrderProperty, value);
        }

        public static readonly DependencyProperty ShownCountProperty =
            DependencyProperty.Register(
                nameof(ShownCount),
                typeof(int),
                typeof(ProgressDetailStrip),
                new FrameworkPropertyMetadata(
                    ProgressDetailOrder.MinShownCount,
                    FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

        /// <summary>How many styles with data are shown side by side, at least one.</summary>
        public int ShownCount
        {
            get => (int)GetValue(ShownCountProperty);
            set => SetValue(ShownCountProperty, value);
        }

        public static readonly DependencyProperty ColorByRarityProperty =
            DependencyProperty.Register(
                nameof(ColorByRarity),
                typeof(bool),
                typeof(ProgressDetailStrip),
                new FrameworkPropertyMetadata(
                    false,
                    FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

        /// <summary>Tint each count with its tier's color instead of the plain text brush.</summary>
        public bool ColorByRarity
        {
            get => (bool)GetValue(ColorByRarityProperty);
            set => SetValue(ColorByRarityProperty, value);
        }

        public static readonly DependencyProperty ReversedProperty =
            DependencyProperty.Register(
                nameof(Reversed),
                typeof(bool),
                typeof(ProgressDetailStrip),
                new FrameworkPropertyMetadata(
                    false,
                    FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

        /// <summary>Ascending rarity (left-aligned and centered footers) instead of descending.</summary>
        public bool Reversed
        {
            get => (bool)GetValue(ReversedProperty);
            set => SetValue(ReversedProperty, value);
        }

        public static readonly DependencyProperty RarityFallsBackToFooterProperty =
            DependencyProperty.Register(
                nameof(RarityFallsBackToFooter),
                typeof(bool),
                typeof(ProgressDetailStrip),
                new FrameworkPropertyMetadata(
                    false,
                    FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

        /// <summary>
        /// For the footer when rarity is assigned to the row above the bar: a game with no trophy
        /// or points data shows its rarity icons here instead, since the row above steps aside.
        /// </summary>
        public bool RarityFallsBackToFooter
        {
            get => (bool)GetValue(RarityFallsBackToFooterProperty);
            set => SetValue(RarityFallsBackToFooterProperty, value);
        }

        public static readonly DependencyProperty YieldsRarityToFooterProperty =
            DependencyProperty.Register(
                nameof(YieldsRarityToFooter),
                typeof(bool),
                typeof(ProgressDetailStrip),
                new FrameworkPropertyMetadata(
                    false,
                    FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

        /// <summary>
        /// For the row above the bar: draws nothing for a game with no trophy or points data, whose
        /// rarity icons the footer shows instead (<see cref="RarityFallsBackToFooter"/>).
        /// </summary>
        public bool YieldsRarityToFooter
        {
            get => (bool)GetValue(YieldsRarityToFooterProperty);
            set => SetValue(YieldsRarityToFooterProperty, value);
        }

        public static readonly DependencyProperty CenterTrophiesBetweenProperty =
            DependencyProperty.Register(
                nameof(CenterTrophiesBetween),
                typeof(bool),
                typeof(ProgressDetailStrip),
                new FrameworkPropertyMetadata(
                    false,
                    FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

        /// <summary>
        /// When the row shows both points and trophies, spreads them across the strip's width:
        /// the points at the outer edge (right, or left when <see cref="Reversed"/>) and the
        /// trophies centered in the space between that edge and the strip's other end, where the
        /// completion badge sits beside it. Needs a finite width; otherwise the row stays packed.
        /// </summary>
        public bool CenterTrophiesBetween
        {
            get => (bool)GetValue(CenterTrophiesBetweenProperty);
            set => SetValue(CenterTrophiesBetweenProperty, value);
        }

        // The icons render through this child so one shadow surface covers all of them, the way
        // each Image used to carry its own; the counts draw shadow-free in OnRender as before.
        private readonly DrawingVisual _iconVisual = new DrawingVisual();
        private readonly List<DetailLayout> _layout = new List<DetailLayout>(4);
        private GameSummaryItem _item;
        private bool _appearanceHooked;
        private bool _resourcesResolved;
        private Typeface _typeface;
        private double _fontSize;
        private double _iconSize;
        private double _pixelsPerDip;
        private Brush _textBrush;
        private readonly Dictionary<string, Brush> _tierBrushes = new Dictionary<string, Brush>(StringComparer.Ordinal);
        private readonly Dictionary<string, ImageSource> _images = new Dictionary<string, ImageSource>(StringComparer.Ordinal);

        public ProgressDetailStrip()
        {
            AddVisualChild(_iconVisual);
            // The strip draws its own tooltip per badge. A placeholder ToolTip makes it the nearest
            // tooltip owner, and cancelling that opening keeps the Progress cell's count tooltip from
            // popping up over the icons and covering theirs.
            ToolTip = string.Empty;
            ToolTipOpening += (_, e) => e.Handled = true;
            DataContextChanged += OnDataContextChanged;
            // Loaded re-fires when the row is recycled or the host is re-parented without a
            // guaranteed Unloaded; the guard keeps the static event from stacking handlers.
            Loaded += (_, __) =>
            {
                if (!_appearanceHooked)
                {
                    _appearanceHooked = true;
                    RarityAppearanceHelper.AppearanceChanged += OnAppearanceChanged;
                }
            };
            Unloaded += (_, __) =>
            {
                if (_appearanceHooked)
                {
                    _appearanceHooked = false;
                    RarityAppearanceHelper.AppearanceChanged -= OnAppearanceChanged;
                }

                CloseToolTip();
            };
        }

        protected override int VisualChildrenCount => 1;

        protected override Visual GetVisualChild(int index)
        {
            if (index != 0)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }

            return _iconVisual;
        }

        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (_item != null)
            {
                PropertyChangedEventManager.RemoveHandler(_item, OnItemPropertyChanged, string.Empty);
            }

            _item = e.NewValue as GameSummaryItem;
            if (_item != null)
            {
                PropertyChangedEventManager.AddHandler(_item, OnItemPropertyChanged, string.Empty);
            }

            InvalidateMeasure();
            InvalidateVisual();
        }

        private void OnItemPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            // Counts, totals and the derived flags all arrive through this; the invalidations
            // are idempotent so a burst of changes still costs one measure and one render.
            InvalidateMeasure();
            InvalidateVisual();
        }

        private void OnAppearanceChanged(object sender, EventArgs e)
        {
            _resourcesResolved = false;
            InvalidateMeasure();
            InvalidateVisual();
        }

        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi);
            _resourcesResolved = false;
            InvalidateMeasure();
            InvalidateVisual();
        }

        // Brushes, glyph images, and the typeface are read from the same resource keys the old
        // styles used (recolors republish them and raise AppearanceChanged, which drops this
        // cache), once per strip rather than per badge per pass.
        private void EnsureResources()
        {
            if (_resourcesResolved)
            {
                return;
            }

            _resourcesResolved = true;
            _textBrush = TryFindResource("PlayAch.Brush.Text") as Brush ?? Brushes.Gray;
            _fontSize = TryFindResource("PlayAch.FontSize.Body") is double size && size > 0 ? size : DefaultFontSize;
            _iconSize = TryFindResource("PlayAch.Size.Icon.Tiny") is double icon && icon > 0 ? icon : DefaultIconSize;
            var fontFamily = TryFindResource("PlayAch.FontFamily.Body") as FontFamily
                             ?? TextElement.GetFontFamily(this)
                             ?? new FontFamily("Segoe UI");
            _typeface = new Typeface(fontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            _pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            _iconVisual.Effect = TryFindResource("BadgeShadow") as Effect;

            _tierBrushes.Clear();
            _images.Clear();
            foreach (var spec in RaritySpecs)
            {
                CacheSpecResources(spec);
            }

            foreach (var spec in TrophySpecs)
            {
                CacheSpecResources(spec);
            }
        }

        private void CacheSpecResources(DetailSpec spec)
        {
            _tierBrushes[spec.BrushKey] = TryFindResource(spec.BrushKey) as Brush;
            _images[spec.ImageKey] = TryFindResource(spec.ImageKey) as ImageSource;
        }

        private static DetailSpec[] SpecsFor(ProgressDetailStyle style)
        {
            switch (style)
            {
                case ProgressDetailStyle.Rarity:
                    return RaritySpecs;
                case ProgressDetailStyle.Trophy:
                    return TrophySpecs;
                case ProgressDetailStyle.Points:
                    return PointsSpecs;
                default:
                    return null;
            }
        }

        // The first ShownCount styles in DetailOrder that the game has data for.
        private List<DetailSpec[]> VisibleGroups(GameSummaryItem item)
        {
            var groups = new List<DetailSpec[]>(ProgressDetailOrder.MaxShownCount);
            var order = DetailOrder;
            if (order == null)
            {
                return groups;
            }

            var noMetadata = (YieldsRarityToFooter || RarityFallsBackToFooter) && !item.HasTrophyOrPointsData;
            if (YieldsRarityToFooter && noMetadata)
            {
                return groups;
            }

            IEnumerable<ProgressDetailStyle> styles = order;
            if (RarityFallsBackToFooter && noMetadata && !order.Contains(ProgressDetailStyle.Rarity))
            {
                styles = order.Concat(new[] { ProgressDetailStyle.Rarity });
            }

            // A platinum that is the game's capstone normally moves to the finish badge. When points
            // lead the row the badge is not a platinum, so that trophy has to show in the trophy group.
            var platinumStaysInRow = item.IsPlatinumFinish && item.TrophyPlatinumTotal > 0 &&
                                     item.CompletionBadgeFor(order) != CompletionBadgeKind.Platinum;

            var limit = ProgressDetailOrder.ClampShownCount(ShownCount);
            foreach (var style in styles)
            {
                if (groups.Count >= limit)
                {
                    break;
                }

                var specs = SpecsFor(style);
                if (specs != null &&
                    (item.HasProgressDetail(style) || (style == ProgressDetailStyle.Trophy && platinumStaysInRow)))
                {
                    groups.Add(specs);
                }
            }

            return groups;
        }

        private IEnumerable<DetailSpec> VisibleSpecs(GameSummaryItem item, DetailSpec[] specs)
        {
            var badge = item.CompletionBadgeFor(DetailOrder);
            var count = specs.Length;
            for (var step = 0; step < count; step++)
            {
                var spec = specs[Reversed ? count - 1 - step : step];
                var value = spec.Count(item);
                if (value < 0 || (value == 0 && !spec.ShowZero) || spec.ShownByBadge == badge)
                {
                    continue;
                }

                yield return spec;
            }
        }

        private ImageSource ResolveImage(DetailSpec spec, GameSummaryItem item)
        {
            if (spec.Image != null)
            {
                return spec.Image(item);
            }

            return _images.TryGetValue(spec.ImageKey, out var image) ? image : null;
        }

        private Brush ResolveTierBrush(DetailSpec spec, GameSummaryItem item)
        {
            if (spec.Brush != null)
            {
                return spec.Brush(item);
            }

            return _tierBrushes.TryGetValue(spec.BrushKey, out var brush) ? brush : null;
        }

        private static string ResolveTooltip(DetailSpec spec, GameSummaryItem item) =>
            spec.Tooltip != null ? spec.Tooltip(item) : ResourceProvider.GetString(spec.TooltipKey);

        private static ImageSource BuildPointsIcon(string family)
        {
            var visuals = ProviderRegistry.ResolveProviderVisualsOrFallback(family);
            return ProviderIconConverter.BuildIcon(visuals.iconKey, visuals.colorHex);
        }

        // The family's platform color, used for the count when counts are colored by tier.
        private static Brush GetPointsBrush(string family)
        {
            var colorHex = ProviderRegistry.ResolveProviderVisualsOrFallback(family).colorHex;
            if (string.IsNullOrWhiteSpace(colorHex))
            {
                return null;
            }

            if (PointsBrushes.TryGetValue(colorHex, out var cached))
            {
                return cached;
            }

            Brush brush = null;
            try
            {
                if (ColorConverter.ConvertFromString(colorHex) is Color color)
                {
                    brush = new SolidColorBrush(color);
                    brush.Freeze();
                }
            }
            catch (FormatException)
            {
            }

            PointsBrushes[colorHex] = brush;
            return brush;
        }

        private void BuildLayout()
        {
            _layout.Clear();
            var item = _item;
            if (item == null)
            {
                return;
            }

            EnsureResources();
            var culture = FormattingCulture.Current ?? CultureInfo.CurrentCulture;
            var x = 0d;
            var group = 0;
            foreach (var specs in VisibleGroups(item))
            {
                // A group whose counts are all zero adds nothing, and no gap either.
                var groupStart = _layout.Count;
                var start = group > 0 ? x + GroupGap : x;
                AddGroupLayout(item, specs, group, culture, ref start);
                if (_layout.Count > groupStart)
                {
                    x = start;
                    group++;
                }
            }
        }

        private void AddGroupLayout(GameSummaryItem item, DetailSpec[] specs, int group, CultureInfo culture, ref double x)
        {
            foreach (var spec in VisibleSpecs(item, specs))
            {
                var tier = ColorByRarity ? ResolveTierBrush(spec, item) : null;
                var brush = tier ?? _textBrush;
                var text = new FormattedText(
                    spec.Count(item).ToString("N0", culture),
                    culture,
                    FlowDirection.LeftToRight,
                    _typeface,
                    _fontSize,
                    brush,
                    _pixelsPerDip);
                var width = ItemSideMargin + _iconSize + TextGap + text.WidthIncludingTrailingWhitespace + ItemSideMargin;
                _layout.Add(new DetailLayout
                {
                    Spec = spec,
                    Text = text,
                    Image = ResolveImage(spec, item),
                    Group = group,
                    Left = x,
                    Width = width
                });
                x += width;
            }
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            BuildLayout();
            if (_layout.Count == 0)
            {
                return new Size(0, 0);
            }

            DropOverflowingGroups(availableSize.Width);
            var last = _layout[_layout.Count - 1];
            var width = last.Left + last.Width;
            if (CenterTrophiesBetween && TrySpreadTrophies(availableSize.Width))
            {
                width = availableSize.Width;
            }

            var height = _iconSize;
            // An enlarged trophy grows upward from the shared bottom edge, so reserve the extra
            // height above and below to keep the other icons vertically centered.
            var maxScale = _layout
                .Select(b => RarityAppearanceHelper.GetIconScale(b.Spec.ImageKey))
                .DefaultIfEmpty(1.0)
                .Max();
            var iconExtra = maxScale > 1.0 ? _iconSize * (maxScale - 1) : 0;
            height = Math.Max(height, _iconSize + 2 * iconExtra);
            foreach (var badge in _layout)
            {
                height = Math.Max(height, badge.Text.Height);
            }

            return new Size(width, height);
        }

        // Moves the points group to the outer edge and centers the trophy group in the strip, when
        // the row has exactly those two groups and they fit without touching. Returns whether it
        // moved anything; the packed layout is left alone otherwise.
        private bool TrySpreadTrophies(double availableWidth)
        {
            if (double.IsInfinity(availableWidth) || double.IsNaN(availableWidth))
            {
                return false;
            }

            var pointsGroup = -1;
            var trophyGroup = -1;
            var groupCount = 0;
            foreach (var entry in _layout)
            {
                groupCount = Math.Max(groupCount, entry.Group + 1);
                if (Array.IndexOf(PointsSpecs, entry.Spec) >= 0)
                {
                    pointsGroup = entry.Group;
                }
                else if (Array.IndexOf(TrophySpecs, entry.Spec) >= 0)
                {
                    trophyGroup = entry.Group;
                }
            }

            if (groupCount != 2 || pointsGroup < 0 || trophyGroup < 0)
            {
                return false;
            }

            double Extent(int group, out double left)
            {
                var min = double.MaxValue;
                var max = 0d;
                foreach (var entry in _layout)
                {
                    if (entry.Group == group)
                    {
                        min = Math.Min(min, entry.Left);
                        max = Math.Max(max, entry.Left + entry.Width);
                    }
                }

                left = min;
                return max - min;
            }

            var pointsWidth = Extent(pointsGroup, out var pointsLeftNow);
            var trophyWidth = Extent(trophyGroup, out var trophyLeftNow);
            var pointsLeft = Reversed ? 0d : availableWidth - pointsWidth;
            var trophyLeft = (availableWidth - trophyWidth) / 2d;
            if (Reversed)
            {
                trophyLeft = Math.Max(trophyLeft, pointsWidth + GroupGap);
            }
            else
            {
                trophyLeft = Math.Min(trophyLeft, pointsLeft - trophyWidth - GroupGap);
            }

            if (trophyLeft < 0 || trophyLeft + trophyWidth > availableWidth)
            {
                return false;
            }

            for (var i = 0; i < _layout.Count; i++)
            {
                var entry = _layout[i];
                if (entry.Group == pointsGroup)
                {
                    entry.Left += pointsLeft - pointsLeftNow;
                }
                else if (entry.Group == trophyGroup)
                {
                    entry.Left += trophyLeft - trophyLeftNow;
                }

                _layout[i] = entry;
            }

            return true;
        }

        // Removes whole trailing groups until the rest fits; the first group stays even when it
        // alone is wider than the space, so the row never goes blank.
        private void DropOverflowingGroups(double availableWidth)
        {
            if (double.IsInfinity(availableWidth) || double.IsNaN(availableWidth))
            {
                return;
            }

            while (_layout.Count > 0)
            {
                var last = _layout[_layout.Count - 1];
                if (last.Group == 0 || last.Left + last.Width <= availableWidth)
                {
                    return;
                }

                var group = last.Group;
                while (_layout.Count > 0 && _layout[_layout.Count - 1].Group == group)
                {
                    _layout.RemoveAt(_layout.Count - 1);
                }
            }
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            var size = RenderSize;
            // A transparent fill gives the whole strip a hit-test surface for the tooltips.
            drawingContext.DrawRectangle(Brushes.Transparent, null, new Rect(size));
            if (_layout.Count == 0)
            {
                using (_iconVisual.RenderOpen())
                {
                }

                return;
            }

            var iconTop = Math.Max(0, (size.Height - _iconSize) / 2);
            using (var icons = _iconVisual.RenderOpen())
            {
                foreach (var badge in _layout)
                {
                    var image = badge.Image;
                    if (image != null)
                    {
                        var rect = FitUniform(image, badge.Left + ItemSideMargin, iconTop, _iconSize);
                        var scale = RarityAppearanceHelper.GetIconScale(badge.Spec.ImageKey);
                        if (Math.Abs(scale - 1.0) > 0.001)
                        {
                            // Resize from the bottom-center so it stays aligned with its neighbors.
                            var w = rect.Width * scale;
                            var h = rect.Height * scale;
                            rect = new Rect(rect.X + (rect.Width - w) / 2, rect.Bottom - h, w, h);
                        }

                        icons.DrawImage(image, rect);
                    }
                }
            }

            foreach (var badge in _layout)
            {
                var textTop = Math.Max(0, (size.Height - badge.Text.Height) / 2);
                drawingContext.DrawText(
                    badge.Text,
                    new Point(badge.Left + ItemSideMargin + _iconSize + TextGap, textTop));
            }
        }

        // DrawImage fills its rect; the Image elements this replaces used Stretch=Uniform, so a
        // glyph that is not square is scaled to fit the box and centered rather than stretched.
        private static Rect FitUniform(ImageSource image, double left, double top, double box)
        {
            var width = image.Width;
            var height = image.Height;
            if (width <= 0 || height <= 0 || double.IsNaN(width) || double.IsNaN(height))
            {
                return new Rect(left, top, box, box);
            }

            var scale = Math.Min(box / width, box / height);
            var drawnWidth = width * scale;
            var drawnHeight = height * scale;
            return new Rect(
                left + (box - drawnWidth) / 2,
                top + (box - drawnHeight) / 2,
                drawnWidth,
                drawnHeight);
        }

        private ToolTip _toolTip;
        private int _hoverIndex = -1;

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var x = e.GetPosition(this).X;
            var index = -1;
            for (var i = 0; i < _layout.Count; i++)
            {
                if (x >= _layout[i].Left && x < _layout[i].Left + _layout[i].Width)
                {
                    index = i;
                    break;
                }
            }

            if (index < 0)
            {
                _hoverIndex = -1;
                CloseToolTip();
                return;
            }

            if (index == _hoverIndex)
            {
                return;
            }

            _hoverIndex = index;
            var badge = _layout[index];
            ShowToolTip(
                _item == null ? null : ResolveTooltip(badge.Spec, _item),
                new Rect(badge.Left, 0, badge.Width, RenderSize.Height));
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            base.OnMouseLeave(e);
            _hoverIndex = -1;
            CloseToolTip();
        }

        // The tooltip service fixes a popup's position when it opens, so over one element it
        // would sit still while the pointer crosses badges; the strip owns one ToolTip and
        // reopens it against the hovered badge's rect instead.
        private void ShowToolTip(string content, Rect badgeRect)
        {
            if (string.IsNullOrEmpty(content))
            {
                CloseToolTip();
                return;
            }

            // Only when the single-game page has opted in to a delay; everywhere else the strip
            // keeps showing at once.
            if (TryGetConfiguredDelay(out var delay))
            {
                CloseToolTip();
                _pendingContent = content;
                _pendingRect = badgeRect;
                if (_showTimer == null)
                {
                    _showTimer = new DispatcherTimer();
                    _showTimer.Tick += OnShowTimerTick;
                }

                _showTimer.Interval = delay;
                _showTimer.Start();
                return;
            }

            OpenToolTipNow(content, badgeRect);
        }

        private DispatcherTimer _showTimer;
        private string _pendingContent;
        private Rect _pendingRect;

        private bool TryGetConfiguredDelay(out TimeSpan delay)
        {
            // Inherited from the page root when the user opts in (see TooltipDelayScope).
            var ms = TooltipDelayScope.GetDelayMilliseconds(this);
            delay = ms > 0 ? TimeSpan.FromMilliseconds(ms) : TimeSpan.Zero;
            return ms > 0;
        }

        private void OnShowTimerTick(object sender, EventArgs e)
        {
            _showTimer.Stop();
            if (!IsMouseOver || _hoverIndex < 0 || string.IsNullOrEmpty(_pendingContent))
            {
                return;
            }

            OpenToolTipNow(_pendingContent, _pendingRect);
        }

        private void OpenToolTipNow(string content, Rect badgeRect)
        {
            if (_toolTip == null)
            {
                _toolTip = new ToolTip
                {
                    PlacementTarget = this,
                    Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
                };
            }

            _toolTip.IsOpen = false;
            _toolTip.Content = content;
            _toolTip.PlacementRectangle = badgeRect;
            _toolTip.IsOpen = true;
        }

        private void CloseToolTip()
        {
            _showTimer?.Stop();
            if (_toolTip != null)
            {
                _toolTip.IsOpen = false;
            }
        }
    }
}
