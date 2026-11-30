using Microsoft.VisualStudio.TestTools.UnitTesting;
using PlayniteAchievements.Services.UI;

namespace PlayniteAchievements.Tests.Services.UI
{
    [TestClass]
    public class CaptureVisibilityPolicyTests
    {
        [TestMethod]
        public void WithNoGameWindowAndVisibilityWantedTheLiveBackdropIsSkipped()
        {
            Assert.IsTrue(CaptureVisibilityPolicy.SkipsLiveBackdrop(wholeMonitor: true, visibleToScreenCapture: true));
        }

        [TestMethod]
        public void WithAKnownGameWindowNothingChanges()
        {
            // The game window's own capture never contains the card, so the card was already visible to recorders.
            Assert.IsFalse(CaptureVisibilityPolicy.SkipsLiveBackdrop(wholeMonitor: false, visibleToScreenCapture: true));
            Assert.IsFalse(CaptureVisibilityPolicy.SkipsLiveBackdrop(wholeMonitor: false, visibleToScreenCapture: false));
        }

        [TestMethod]
        public void WithTheSettingOffTheOriginalBehaviourIsKept()
        {
            Assert.IsFalse(CaptureVisibilityPolicy.SkipsLiveBackdrop(wholeMonitor: true, visibleToScreenCapture: false));
        }
    }
}
