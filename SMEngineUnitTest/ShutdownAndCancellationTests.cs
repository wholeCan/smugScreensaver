using Microsoft.VisualStudio.TestTools.UnitTesting;
using SMEngine;
using SmugMug.NET;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace SMEngineUnitTest
{
    [TestClass]
    public class ShutdownAndCancellationTests
    {
        [TestMethod]
        public void EngineShutdown_DoesNotBlockWhenBackgroundThreadsAreBusy()
        {
            var engine = new CSMEngine(doStart: false, appname: "unitTest");
            using (var gate = new ManualResetEventSlim(false))
            {
                // Simulate background threads stuck on slow network I/O
                var slowAlbumThread = new Thread(() => gate.Wait(TimeSpan.FromSeconds(10))) { IsBackground = true };
                var slowImageThread = new Thread(() => gate.Wait(TimeSpan.FromSeconds(10))) { IsBackground = true };
                slowAlbumThread.Start();
                slowImageThread.Start();

                engine.TAlbumLoad = slowAlbumThread;
                engine.imageCollectionThread = slowImageThread;
                engine.Running = true;

                try
                {
                    var sw = Stopwatch.StartNew();
                    engine.shutdown();
                    sw.Stop();

                    // Previously blocked up to 5s + 5s in Thread.Join() on the calling (UI) thread.
                    Assert.IsTrue(sw.ElapsedMilliseconds < 500, $"Expected non-blocking shutdown, took {sw.ElapsedMilliseconds}ms");
                    Assert.IsFalse(engine.Running, "Engine.Running should be set to false on shutdown.");
                    Assert.IsTrue(engine.IsCancellationRequested, "Engine CancellationTokenSource should be cancelled on shutdown.");
                }
                finally
                {
                    gate.Set();
                    slowAlbumThread.Join(TimeSpan.FromSeconds(2));
                    slowImageThread.Join(TimeSpan.FromSeconds(2));
                }
            }
        }

        [TestMethod]
        public void EngineShutdown_IsIdempotentAndThreadSafe()
        {
            var engine = new CSMEngine(doStart: false, appname: "unitTest");

            Parallel.For(0, 8, _ => engine.shutdown());
            engine.shutdown();

            Assert.IsTrue(engine.IsCancellationRequested);
            Assert.IsFalse(engine.Running);
        }

        [TestMethod]
        public void AvailableMemoryMB_ReturnsPositiveValueQuickly()
        {
            var engine = new CSMEngine(doStart: false, appname: "unitTest");
            try
            {
                var sw = Stopwatch.StartNew();
                var availMb = engine.AvailableMemoryMB;
                sw.Stop();

                Assert.IsTrue(availMb > 0, $"Expected positive available memory MB, got {availMb}");
                Assert.IsTrue(sw.ElapsedMilliseconds < 500, $"Expected instant memory query via GlobalMemoryStatusEx, took {sw.ElapsedMilliseconds}ms");
            }
            finally
            {
                engine.shutdown();
            }
        }

        [TestMethod]
        public void TrackerShutdown_SendsPayloadOnceEvenWhenCalledMultipleTimes()
        {
            int sendCount = 0;
            string lastPayload = null;

            var tracker = new Tracker(
                new TrackerDetails
                {
                    AppName = "unitTestApp",
                    Host = "testHost",
                    Username = "testUser",
                    LaunchMode = "manual"
                },
                sendOverride: (endpoint, payload, token) =>
                {
                    Interlocked.Increment(ref sendCount);
                    lastPayload = payload;
                    return Task.CompletedTask;
                },
                sendInitialStartupPing: false);

            try
            {
                // Simulate multi-monitor closes + global exit hooks calling shutdown multiple times
                tracker.shutdown(42);
                tracker.shutdown(42);
                tracker.shutdown(99);

                Assert.AreEqual(1, sendCount, "Tracker shutdown should only send once per tracker instance.");
                Assert.IsNotNull(lastPayload);
                StringAssert.Contains(lastPayload, "\"triggeredBy\":\"shutdown\"");
                StringAssert.Contains(lastPayload, "\"imageCounter\":\"42\"");
                StringAssert.Contains(lastPayload, "\"username\":\"testUser\"");
            }
            finally
            {
                tracker.Dispose();
            }
        }

        [TestMethod]
        public void TrackerShutdown_TimesOutPromptlyWhenEndpointHangs()
        {
            bool tokenCancelled = false;

            var tracker = new Tracker(
                new TrackerDetails
                {
                    AppName = "unitTestApp",
                    Host = "testHost",
                    Username = "testUser",
                    LaunchMode = "manual"
                },
                sendOverride: async (endpoint, payload, token) =>
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        tokenCancelled = true;
                        throw;
                    }
                },
                sendInitialStartupPing: false);

            try
            {
                var sw = Stopwatch.StartNew();
                tracker.shutdown(7);
                sw.Stop();

                Assert.IsTrue(tokenCancelled, "Hung shutdown HTTP request should be cancelled by the shutdown timeout.");
                Assert.IsTrue(sw.ElapsedMilliseconds < 4000, $"Expected bounded shutdown timeout (~2s), took {sw.ElapsedMilliseconds}ms");
            }
            finally
            {
                tracker.Dispose();
            }
        }

        [TestMethod]
        public void TrackerUpdateImageCounter_DoesNotDecreaseAcrossMultipleMonitors()
        {
            var tracker = new Tracker(
                new TrackerDetails { AppName = "unitTestApp", Host = "testHost", Username = "testUser", LaunchMode = "manual" },
                sendOverride: (e, p, t) => Task.CompletedTask,
                sendInitialStartupPing: false);
            try
            {
                tracker.UpdateImageCounter(10);
                tracker.UpdateImageCounter(0);
                tracker.UpdateImageCounter(5);

                Assert.AreEqual(10, tracker.GetLastImageCounter(), "Lower counter from a second monitor must not overwrite a higher count.");

                tracker.UpdateImageCounter(15);
                Assert.AreEqual(15, tracker.GetLastImageCounter());
            }
            finally
            {
                tracker.Dispose();
            }
        }

        [TestMethod]
        public void TrackerEarlyShutdown_SendsShutdownPingWhenStartupNeverCompleted()
        {
            int sendCount = 0;
            string capturedPayload = null;
            var bootedAt = DateTime.Now.AddSeconds(-12);

            Tracker.SendEarlyShutdown(
                appName: "andyScreenSaver",
                host: "testHost",
                username: "cachedUser",
                launchMode: "manual",
                bootedAt: bootedAt,
                sendOverride: (endpoint, payload, token) =>
                {
                    Interlocked.Increment(ref sendCount);
                    capturedPayload = payload;
                    return Task.CompletedTask;
                },
                endpointOverride: "http://localhost/tracker-test");

            Assert.AreEqual(1, sendCount, "Early shutdown should deliver one shutdown ping.");
            Assert.IsNotNull(capturedPayload);
            StringAssert.Contains(capturedPayload, "\"triggeredBy\":\"shutdown\"");
            StringAssert.Contains(capturedPayload, "\"username\":\"cachedUser\"");
            StringAssert.Contains(capturedPayload, "\"startMode\":\"manual\"");
            Assert.IsFalse(capturedPayload.Contains("\"uptimeSeconds\":0,"), $"Expected real elapsed uptime (~12s), got: {capturedPayload}");
        }

        [TestMethod]
        public void ImageDictionaryCache_TryLoad_CancelsPromptlyWhenTokenCancelled()
        {
            var tempAppName = "smugUnitTest_" + Guid.NewGuid().ToString("N");
            var images = new Dictionary<string, CSMEngine.ImageSet>();
            for (int i = 0; i < 500; i++)
            {
                images["key_" + i] = new CSMEngine.ImageSet(
                    "https://photos.smugmug.com/img" + i + ".jpg",
                    "caption",
                    "file" + i + ".jpg",
                    DateTime.UtcNow,
                    "folder",
                    "album");
            }

            try
            {
                ImageDictionaryCache.Save(
                    tempAppName,
                    fingerprint: "test-fp",
                    createdUtc: DateTime.UtcNow,
                    images: images,
                    playedImages: new Dictionary<string, CSMEngine.ImageSet>(),
                    albumCount: 1);

                using (var cts = new CancellationTokenSource())
                {
                    cts.Cancel();

                    var targetImages = new Dictionary<string, CSMEngine.ImageSet>();
                    var targetPlayed = new Dictionary<string, CSMEngine.ImageSet>();

                    Assert.ThrowsException<OperationCanceledException>(() =>
                    {
                        ImageDictionaryCache.TryLoad(
                            tempAppName,
                            fingerprint: "test-fp",
                            maxAge: TimeSpan.FromDays(1),
                            dictionaryLock: targetImages,
                            targetImages: targetImages,
                            targetPlayedImages: targetPlayed,
                            out _,
                            out _,
                            cancellationToken: cts.Token);
                    });

                    Assert.AreEqual(0, targetImages.Count, "No entries should be loaded when already cancelled.");
                }
            }
            finally
            {
                ImageDictionaryCache.Invalidate(tempAppName);
            }
        }

        [TestMethod]
        public async Task SmugMugApi_GetWithCancelledToken_ThrowsOperationCanceledImmediately()
        {
            var api = new SmugMugAPI(LoginType.Anonymous, new OAuthCredentials("dummyKey"));
            using (var cts = new CancellationTokenSource())
            {
                cts.Cancel();

                var sw = Stopwatch.StartNew();
                await Assert.ThrowsExceptionAsync<OperationCanceledException>(
                    () => api.GetUser("someone", cts.Token));
                await Assert.ThrowsExceptionAsync<OperationCanceledException>(
                    () => api.GetAuthenticatedUser(cts.Token));
                sw.Stop();

                Assert.IsTrue(sw.ElapsedMilliseconds < 500, $"Cancelled API calls should abort immediately without network/retry, took {sw.ElapsedMilliseconds}ms");
            }
        }
    }
}
