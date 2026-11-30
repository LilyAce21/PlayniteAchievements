using PlayniteAchievements.Providers;
using PlayniteAchievements.Providers.Local;

namespace PlayniteAchievements.Services
{
    public partial class NotificationPublisher
    {
        private static bool ReducedSantodanNotificationEffects =>
            ProviderRegistry.Settings<LocalSettings>().ReduceForkNotificationEffects;

        private const string SantodanReducedEffectsCssRules =
            "*,*::before,*::after{box-shadow:none!important;text-shadow:none!important;filter:none!important;backdrop-filter:none!important;-webkit-text-stroke:0!important;transition:none!important;animation-duration:0.001ms!important;animation-delay:0s!important;animation-iteration-count:1!important;}";

        /// <summary>Style tag appended to the SAN host page when "Reduce fork notification effects" is on.</summary>
        private static string SantodanReducedEffectsStyleTag() =>
            ReducedSantodanNotificationEffects ? "<style>" + SantodanReducedEffectsCssRules + "</style>" : string.Empty;
    }
}
