namespace PlayniteAchievements.Services.UI
{
    /// <summary>
    /// Decides whether a notification's live blurred background may run, given that the notification should stay visible
    /// to screen recorders and streams (OBS, Discord, Steam Remote Play and so on).
    ///
    /// The live background captures what is behind the card. With a known game window it captures that window alone, which
    /// never contains the card, so the card is visible to recorders as it is. With no game window it has to capture the
    /// whole monitor, and the card (and its backdrop window) must then be hidden from capture or they would be blurred
    /// into their own background; but a window hidden from capture is hidden from every recorder too. So when the card
    /// should be visible to recorders, the whole-monitor background is not started at all: the card shows its own
    /// background and nothing is hidden. Nothing about the game-window case changes.
    /// </summary>
    internal static class CaptureVisibilityPolicy
    {
        public const string SkippedReason = "kept visible to screen capture (no game window to capture, so no live blur)";

        public static bool SkipsLiveBackdrop(bool wholeMonitor, bool visibleToScreenCapture) =>
            wholeMonitor && visibleToScreenCapture;
    }
}
