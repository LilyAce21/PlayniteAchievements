namespace PlayniteAchievements.Models.Settings
{
    public partial class PersistedSettings
    {
        /// <summary>
        /// Keeps achievement notifications visible to screen recorders and streams. A notification's live blurred
        /// background has to hide the card from capture when it has no game window to capture and falls back to the whole
        /// monitor; with this on, that fallback skips the live blur instead, so the card is never hidden from capture.
        /// </summary>
        public bool NotificationsVisibleToScreenCapture { get; set; } = true;
    }
}
