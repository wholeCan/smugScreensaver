using Microsoft.VisualStudio.TestTools.UnitTesting;
using SMEngine;
using System;

namespace SMEngineUnitTest
{
    [TestClass]
    public class ScheduleExpirationTests
    {
        [TestMethod]
        public void ScreensaverExpired_InsideActiveHours_ReturnsFalseEvenAfterMaxRuntime()
        {
            var engine = new CSMEngine(doStart: false, appname: "unitTestSchedule");
            try
            {
                engine.Settings.startTime = 730;
                engine.Settings.stopTime = 2300;

                // Noon is inside active hours in both Debug (400-2300) and Release (730-2300)
                var noon = new DateTime(2026, 12, 4, 12, 0, 0);
                engine.ManualInterruptExpiration = noon.AddHours(-2);

                Assert.IsFalse(engine.screensaverExpired(noon));
                Assert.IsFalse(engine.Expired);
            }
            finally
            {
                engine.shutdown();
            }
        }

        [TestMethod]
        public void ScreensaverExpired_OutsideActiveHours_BeforeMaxRuntime_ReturnsFalse()
        {
            var engine = new CSMEngine(doStart: false, appname: "unitTestSchedule");
            try
            {
                engine.Settings.startTime = 730;
                engine.Settings.stopTime = 2300;

                // 23:30 is outside active hours in both Debug and Release, but only 15s elapsed (< 1m Debug, < 30m Release)
                var lateNight = new DateTime(2026, 12, 4, 23, 30, 0);
                engine.ManualInterruptExpiration = lateNight.AddSeconds(-15);

                Assert.IsFalse(engine.screensaverExpired(lateNight));
                Assert.IsFalse(engine.Expired);
            }
            finally
            {
                engine.shutdown();
            }
        }

        [TestMethod]
        public void ScreensaverExpired_OutsideActiveHours_AfterMaxRuntime_ReturnsTrue()
        {
            var engine = new CSMEngine(doStart: false, appname: "unitTestSchedule");
            try
            {
                engine.Settings.startTime = 730;
                engine.Settings.stopTime = 2300;

                // 23:30 is outside active hours and 45 minutes exceeds max runtime in both Debug (1m) and Release (30m)
                var lateNight = new DateTime(2026, 12, 4, 23, 30, 0);
                engine.ManualInterruptExpiration = lateNight.AddMinutes(-45);

                Assert.IsTrue(engine.screensaverExpired(lateNight));
                Assert.IsTrue(engine.Expired);
            }
            finally
            {
                engine.shutdown();
            }
        }

        [TestMethod]
        public void ResetExpiredImageCollection_WakesSlideshowAndClearsTimeWentBlack()
        {
            var engine = new CSMEngine(doStart: false, appname: "unitTestSchedule");
            try
            {
                engine.Settings.startTime = 730;
                engine.Settings.stopTime = 2300;

                var lateNight = new DateTime(2026, 12, 4, 23, 30, 0);
                engine.ManualInterruptExpiration = lateNight.AddMinutes(-45);

                Assert.IsTrue(engine.screensaverExpired(lateNight));
                using (var pixel = engine.getBlackImagePixel())
                {
                    Assert.AreEqual(1, pixel.Width);
                    Assert.AreEqual(1, pixel.Height);
                }
                Assert.IsNotNull(engine.TimeWentBlack);

                // Wake up at lateNight
                engine.resetExpiredImageCollection(lateNight);

                Assert.IsFalse(engine.Expired);
                Assert.IsNull(engine.TimeWentBlack);
                Assert.IsFalse(engine.screensaverExpired(lateNight.AddSeconds(10)), "Should stay awake right after manual wake-up.");
            }
            finally
            {
                engine.shutdown();
            }
        }

        [TestMethod]
        public void ResetExpiredImageCollection_WhenNotExpired_DoesNotResetTimer()
        {
            var engine = new CSMEngine(doStart: false, appname: "unitTestSchedule");
            try
            {
                var original = new DateTime(2026, 12, 4, 23, 0, 0);
                engine.ManualInterruptExpiration = original;
                engine.Expired = false;

                engine.resetExpiredImageCollection(original.AddSeconds(20));

                Assert.AreEqual(original, engine.ManualInterruptExpiration, "Timer should not reset when not expired.");
            }
            finally
            {
                engine.shutdown();
            }
        }
    }
}
