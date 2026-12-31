# Fork changes: theme integration performance and scrolling

Additions to the desktop theme controls in this fork, for Mythos and FusionY.

## Opting in (theme side)

Both markers go on the `ContentControl` that hosts a PlayniteAchievements control.
Themes without them behave as before.

| Marker | Effect | Used on |
| --- | --- | --- |
| `Tag="PlayAch.DeferWhenHidden"` | No data work while the host is hidden | Views behind Mythos "View All" and in the FusionY Achievements tab |
| `Uid="PlayAch.PageScrollFirst"` | Scroll the list into view when it appears; scrolling up returns to the page | FusionY achievement grid |

## 1. Unlocked compact list reuses its row

`AchievementCompactUnlockedListControl.xaml.cs`

The row used to receive a new list on every refresh, which rebuilt every icon and restarted its
image and glow loading. It now keeps one collection and updates it in place. No opt-in needed.

## 2. Deferred loading of hidden views

`ThemeControlBase.cs`, `AchievementDataGridControl.xaml.cs`, `AchievementViewItemControl.xaml.cs`

A marked control skips its data work while its host is hidden and catches up when shown. The host's
visibility is tested, not the control's, so a control that hides itself cannot get stuck. The controls
are still created when the theme loads.

## 3. Achievement grid scrolling

`Views/Helpers/WindowWheelScrollClaim.cs`

- When a marked control appears (for example when its tab is opened), the page scrolls until the
  control is in view, without going past its top edge. It adjusts once more after 250 ms, as rows arrive.
- Scrolling up with the list already at its top moves the page instead. Scrolling down always
  scrolls the list.

The marker's name, `PageScrollFirst`, comes from an earlier version that also moved the page first
when scrolling down. That behaviour was removed.

## 4. Achievement grid starts at the top for a different game

`AchievementDataGridControl.xaml.cs`

Switching games returns the grid to the top. Leaving the view and coming back with the same game
selected keeps its scroll position. No opt-in needed.
