using Microsoft.VisualStudio.TestTools.UnitTesting;
using SMEngine;
using System;
using System.Collections.Generic;
using System.Data;
using System.IO;

namespace SMEngineUnitTest
{
    [TestClass]
    public class ImageDictionaryCacheTests
    {
        private static string NewTempAppName() => "smugCacheTest_" + Guid.NewGuid().ToString("N");

        private static void CleanupCache(string appName)
        {
            try
            {
                ImageDictionaryCache.Invalidate(appName);
                var cacheFile = ImageDictionaryCache.GetCompressedCacheFilePath(appName);
                var cacheDir = Path.GetDirectoryName(cacheFile);
                var appDir = cacheDir != null ? Path.GetDirectoryName(cacheDir) : null;
                if (cacheDir != null && Directory.Exists(cacheDir)) Directory.Delete(cacheDir, true);
                if (appDir != null && Directory.Exists(appDir)) Directory.Delete(appDir, true);
            }
            catch { }
        }

        [TestMethod]
        public void SaveAndTryLoad_RoundTripsImagesPlayedImagesAndVideoMetadata()
        {
            var appName = NewTempAppName();
            var createdUtc = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
            var photo = new CSMEngine.ImageSet(
                "https://photos.smugmug.com/photo1.jpg",
                "Sunset",
                "IMG_001.jpg",
                new DateTime(2026, 6, 15),
                "Travel",
                "Hawaii");
            var video = new CSMEngine.ImageSet(
                "https://photos.smugmug.com/thumb.jpg",
                "Waves",
                "VID_002.mp4",
                new DateTime(2026, 6, 16),
                "Travel",
                "Hawaii")
            {
                IsVideo = true,
                VideoSource = "https://video.smugmug.com/vid2.mp4"
            };
            var played = new CSMEngine.ImageSet(
                "https://photos.smugmug.com/played.jpg",
                "Already shown",
                "IMG_003.jpg",
                new DateTime(2026, 6, 17),
                "Family",
                "2026");

            var images = new Dictionary<string, CSMEngine.ImageSet>
            {
                ["k1"] = photo,
                ["k2"] = video
            };
            var playedImages = new Dictionary<string, CSMEngine.ImageSet>
            {
                ["p1"] = played
            };

            try
            {
                ImageDictionaryCache.Save(appName, "fp-roundtrip", createdUtc, images, playedImages, albumCount: 42);

                var loadedImages = new Dictionary<string, CSMEngine.ImageSet>();
                var loadedPlayed = new Dictionary<string, CSMEngine.ImageSet>();
                var hit = ImageDictionaryCache.TryLoad(
                    appName,
                    "fp-roundtrip",
                    TimeSpan.FromDays(3),
                    loadedImages,
                    loadedImages,
                    loadedPlayed,
                    out var albumCount,
                    out var readCreatedUtc);

                Assert.IsTrue(hit, "Expected cache hit for freshly saved file.");
                Assert.AreEqual(42, albumCount);
                Assert.AreEqual(createdUtc, readCreatedUtc.ToUniversalTime());
                Assert.AreEqual(2, loadedImages.Count);
                Assert.AreEqual(1, loadedPlayed.Count);

                Assert.AreEqual("https://photos.smugmug.com/photo1.jpg", loadedImages["k1"].ImageURL);
                Assert.AreEqual("Sunset", loadedImages["k1"].Caption);
                Assert.IsFalse(loadedImages["k1"].IsVideo);

                Assert.IsTrue(loadedImages["k2"].IsVideo);
                Assert.AreEqual("https://video.smugmug.com/vid2.mp4", loadedImages["k2"].VideoSource);

                Assert.AreEqual("Already shown", loadedPlayed["p1"].Caption);
            }
            finally
            {
                CleanupCache(appName);
            }
        }

        [TestMethod]
        public void TryLoad_ReturnsFalseWhenFileMissing()
        {
            var appName = NewTempAppName();
            try
            {
                var target = new Dictionary<string, CSMEngine.ImageSet>();
                var played = new Dictionary<string, CSMEngine.ImageSet>();

                var hit = ImageDictionaryCache.TryLoad(
                    appName, "fp-missing", TimeSpan.FromDays(3), target, target, played, out _, out _);

                Assert.IsFalse(hit);
                Assert.AreEqual(0, target.Count);
            }
            finally
            {
                CleanupCache(appName);
            }
        }

        [TestMethod]
        public void TryLoad_ReturnsFalseWhenFingerprintMismatches()
        {
            var appName = NewTempAppName();
            try
            {
                var images = new Dictionary<string, CSMEngine.ImageSet>
                {
                    ["k1"] = new CSMEngine.ImageSet("https://photos.smugmug.com/1.jpg", "", "1.jpg", DateTime.UtcNow, "Cat", "Alb")
                };
                ImageDictionaryCache.Save(appName, "fp-old", DateTime.UtcNow, images, new Dictionary<string, CSMEngine.ImageSet>(), 1);

                var target = new Dictionary<string, CSMEngine.ImageSet>();
                var played = new Dictionary<string, CSMEngine.ImageSet>();
                var hit = ImageDictionaryCache.TryLoad(
                    appName, "fp-new", TimeSpan.FromDays(3), target, target, played, out _, out _);

                Assert.IsFalse(hit, "Fingerprint mismatch must cause a cache miss.");
                Assert.AreEqual(0, target.Count, "Target dictionary must not be modified on fingerprint mismatch.");
            }
            finally
            {
                CleanupCache(appName);
            }
        }

        [TestMethod]
        public void TryLoad_ReturnsFalseWhenCacheExpired()
        {
            var appName = NewTempAppName();
            try
            {
                var images = new Dictionary<string, CSMEngine.ImageSet>
                {
                    ["k1"] = new CSMEngine.ImageSet("https://photos.smugmug.com/1.jpg", "", "1.jpg", DateTime.UtcNow, "Cat", "Alb")
                };
                var expiredCreatedUtc = DateTime.UtcNow.AddDays(-5);
                ImageDictionaryCache.Save(appName, "fp-expired", expiredCreatedUtc, images, new Dictionary<string, CSMEngine.ImageSet>(), 1);

                var target = new Dictionary<string, CSMEngine.ImageSet>();
                var played = new Dictionary<string, CSMEngine.ImageSet>();
                var hit = ImageDictionaryCache.TryLoad(
                    appName, "fp-expired", TimeSpan.FromDays(3), target, target, played, out _, out _);

                Assert.IsFalse(hit, "Expired cache must cause a cache miss.");
                Assert.AreEqual(0, target.Count, "Target dictionary must not be populated for expired cache.");
            }
            finally
            {
                CleanupCache(appName);
            }
        }

        [TestMethod]
        public void TryLoad_ReturnsFalseOnCorruptGzipFile()
        {
            var appName = NewTempAppName();
            try
            {
                var path = ImageDictionaryCache.GetCompressedCacheFilePath(appName);
                File.WriteAllBytes(path, new byte[] { 0x1F, 0x8B, 0x08, 0x00, 0xFF, 0xFE, 0x01, 0x02 });

                var target = new Dictionary<string, CSMEngine.ImageSet>();
                var played = new Dictionary<string, CSMEngine.ImageSet>();
                var hit = ImageDictionaryCache.TryLoad(
                    appName, "fp-corrupt", TimeSpan.FromDays(3), target, target, played, out _, out _);

                Assert.IsFalse(hit, "Corrupt cache file must cleanly return false.");
            }
            finally
            {
                CleanupCache(appName);
            }
        }

        [TestMethod]
        public void ComputeFingerprint_ChangesWhenSettingsUsersExcludedOrSelectedAlbumsChange()
        {
            var galleryTable = new DataTable();
            galleryTable.Columns.Add("Category", typeof(string));
            galleryTable.Columns.Add("Album", typeof(string));
            galleryTable.Rows.Add("Travel", "Japan");

            var settingsA = new CSettings { load_all = true, excludedFolders = new List<string> { "Archived" } };
            var fpBase = ImageDictionaryCache.ComputeFingerprint(settingsA, galleryTable, new[] { "MY_NAME" });

            // User list changed
            var fpDifferentUsers = ImageDictionaryCache.ComputeFingerprint(settingsA, galleryTable, new[] { "MY_NAME", "otheruser" });
            Assert.AreNotEqual(fpBase, fpDifferentUsers);

            // Excluded folders changed
            var settingsExcluded = new CSettings { load_all = true, excludedFolders = new List<string> { "Archived", "Surveilance" } };
            var fpDifferentExcluded = ImageDictionaryCache.ComputeFingerprint(settingsExcluded, galleryTable, new[] { "MY_NAME" });
            Assert.AreNotEqual(fpBase, fpDifferentExcluded);

            // load_all toggled to false (selected-gallery mode)
            var settingsSelected = new CSettings { load_all = false, excludedFolders = new List<string> { "Archived" } };
            var fpSelectedOne = ImageDictionaryCache.ComputeFingerprint(settingsSelected, galleryTable, new[] { "MY_NAME" });
            Assert.AreNotEqual(fpBase, fpSelectedOne);

            // Adding another selected album changes fingerprint in selected mode
            galleryTable.Rows.Add("Family", "2026");
            var fpSelectedTwo = ImageDictionaryCache.ComputeFingerprint(settingsSelected, galleryTable, new[] { "MY_NAME" });
            Assert.AreNotEqual(fpSelectedOne, fpSelectedTwo);
        }

        [TestMethod]
        public void RegisterCacheImageFailure_InvalidatesCacheAfterThreshold()
        {
            var appName = NewTempAppName();
            var engine = new CSMEngine(doStart: false, appname: appName);
            try
            {
                var images = new Dictionary<string, CSMEngine.ImageSet>
                {
                    ["k1"] = new CSMEngine.ImageSet("https://photos.smugmug.com/1.jpg", "", "1.jpg", DateTime.UtcNow, "Cat", "Alb")
                };
                ImageDictionaryCache.Save(appName, "fp-fail", DateTime.UtcNow, images, new Dictionary<string, CSMEngine.ImageSet>(), 1);
                var cachePath = ImageDictionaryCache.GetCompressedCacheFilePath(appName);
                Assert.IsTrue(File.Exists(cachePath));

                engine.DictionaryLoadedFromCache = true;
                // Prevent background network reload from firing during test
                engine.IsLoadingAlbums1 = true;

                // First 10 failures stay within threshold (MaxCacheImageFailures == 10)
                for (int i = 0; i < 10; i++)
                {
                    engine.RegisterCacheImageFailure();
                }
                Assert.IsTrue(engine.DictionaryLoadedFromCache, "Cache should remain valid up to the failure threshold.");
                Assert.IsTrue(File.Exists(cachePath));

                // 11th failure exceeds threshold and invalidates cache
                engine.RegisterCacheImageFailure();
                Assert.IsFalse(engine.DictionaryLoadedFromCache, "Cache flag should reset after exceeding failure threshold.");
                Assert.IsFalse(File.Exists(cachePath), "On-disk cache file should be deleted on invalidation.");
            }
            finally
            {
                engine.shutdown();
                CleanupCache(appName);
            }
        }
    }
}
