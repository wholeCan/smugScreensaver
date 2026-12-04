using andyScreenSaver.windows.Helpers;
using andyScreenSaver.windows.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace andyScreenSaverUnitTest
{
    [TestClass]
    public class MouseAndStateServiceTests
    {
        [TestMethod]
        public void MouseActivityMonitor_ExceedingThresholdWithinWindow_ReturnsTrue()
        {
            var monitor = new MouseActivityMonitor(maxMouseMoves: 5, resetTimeMilliseconds: 1000);

            bool triggered = false;
            for (int i = 0; i <= 5; i++)
            {
                triggered = monitor.RecordMouseMove();
                if (i < 5)
                {
                    Assert.IsFalse(triggered, $"Move {i + 1} should not exceed threshold of 5.");
                }
            }

            Assert.IsTrue(triggered, "6th move within reset window should exceed maxMouseMoves == 5.");
        }

        [TestMethod]
        public void MouseActivityMonitor_AfterResetWindow_ResetsCountAndReturnsFalse()
        {
            var monitor = new MouseActivityMonitor(maxMouseMoves: 3, resetTimeMilliseconds: 40);

            Assert.IsFalse(monitor.RecordMouseMove());
            Assert.IsFalse(monitor.RecordMouseMove());
            Assert.IsFalse(monitor.RecordMouseMove());

            // Wait past the reset window so the jiggle counter resets to 0
            Thread.Sleep(70);

            Assert.IsFalse(monitor.RecordMouseMove(), "Move after reset window should reset counter instead of triggering.");
            Assert.AreEqual(0, monitor.TotalMouseMoves);
        }

        [TestMethod]
        public void MouseActivityMonitor_ShouldHideCursor_RespectsIdleDuration()
        {
            var monitor = new MouseActivityMonitor();
            monitor.Reset();

            Assert.IsFalse(monitor.ShouldHideCursor(secondsToHide: 3));
            Assert.IsTrue(monitor.ShouldHideCursor(secondsToHide: -1));
        }

        [TestMethod]
        public void ScreensaverStateManager_TogglesPauseAndStatsIndependently()
        {
            var state = new ScreensaverStateManager();
            Assert.IsFalse(state.IsPaused);
            Assert.IsFalse(state.StatsEnabled);
            Assert.IsFalse(state.ScreensaverModeDisabled);

            state.TogglePause();
            Assert.IsTrue(state.IsPaused);
            Assert.IsFalse(state.StatsEnabled);

            state.ToggleStats();
            Assert.IsTrue(state.IsPaused);
            Assert.IsTrue(state.StatsEnabled);

            state.TogglePause();
            Assert.IsFalse(state.IsPaused);
            Assert.IsTrue(state.StatsEnabled);
        }

        [TestMethod]
        public async Task ImageUpdateService_PauseResumeAndStop_ControlsUpdateLoop()
        {
            int callCount = 0;
            var firstRun = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var resumedRun = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int targetAfterResume = int.MaxValue;

            var service = new ImageUpdateService(
                updateAction: () =>
                {
                    var count = Interlocked.Increment(ref callCount);
                    if (count >= 1) firstRun.TrySetResult(true);
                    if (count >= targetAfterResume) resumedRun.TrySetResult(true);
                    return Task.CompletedTask;
                },
                calculateDelayMs: () => 15,
                logError: (ex, msg) => Assert.Fail($"Unexpected error: {msg} ({ex})"));

            try
            {
                service.Start();
                var completed = await Task.WhenAny(firstRun.Task, Task.Delay(2000));
                Assert.AreSame(firstRun.Task, completed, "Update loop should invoke updateAction after Start().");

                // Pause and confirm calls stop incrementing
                service.Pause();
                await Task.Delay(50);
                var countWhilePaused = Volatile.Read(ref callCount);
                await Task.Delay(80);
                Assert.AreEqual(countWhilePaused, Volatile.Read(ref callCount), "Update loop must not run while paused.");

                // Resume and confirm updates restart
                Volatile.Write(ref targetAfterResume, countWhilePaused + 1);
                service.Resume();
                var resumed = await Task.WhenAny(resumedRun.Task, Task.Delay(2000));
                Assert.AreSame(resumedRun.Task, resumed, "Update loop should resume invoking updateAction after Resume().");

                service.Stop();
                await Task.Delay(60);
                Assert.IsFalse(service.IsRunning, "Service should report IsRunning == false after Stop().");
            }
            finally
            {
                service.Dispose();
            }
        }

        [TestMethod]
        public async Task AsyncManualResetEvent_SetResetAndCancellation_WorkCorrectly()
        {
            var mre = new AsyncManualResetEvent(initialState: false);

            // Cancelled while unset throws OperationCanceledException
            using (var cts = new CancellationTokenSource(50))
            {
                await Assert.ThrowsExceptionAsync<OperationCanceledException>(() => mre.WaitAsync(cts.Token));
            }

            // Set unblocks waiters
            var waitTask = mre.WaitAsync();
            Assert.IsFalse(waitTask.IsCompleted);
            mre.Set();
            await waitTask;
            Assert.IsTrue(waitTask.IsCompleted);

            // Reset blocks subsequent waiters again
            mre.Reset();
            var blockedAgain = mre.WaitAsync();
            Assert.IsFalse(blockedAgain.IsCompleted);
            mre.Set();
            await blockedAgain;
        }
    }
}
