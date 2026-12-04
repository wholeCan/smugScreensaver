using andyScreenSaver.windows.Helpers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SMEngine;
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;

namespace andyScreenSaverUnitTest
{
    [TestClass]
    public class CaptionAndInitialImageTests
    {
        private static void WriteSolidJpeg(string path, Color color, int width = 8, int height = 6)
        {
            using (var bmp = new Bitmap(width, height))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(color);
                }
                bmp.Save(path, ImageFormat.Jpeg);
            }
        }

        [TestMethod]
        public void CaptionBuilder_FormatsCategoryAlbumAndCaption()
        {
            var full = new CSMEngine.ImageSet("u", "Golden hour", "img.jpg", DateTime.UtcNow, "Travel", "Iceland");
            Assert.AreEqual("Travel: Iceland: Golden hour", CaptionBuilder.Build(full));

            var noCaption = new CSMEngine.ImageSet("u", "", "img.jpg", DateTime.UtcNow, "Travel", "Iceland");
            Assert.AreEqual("Travel: Iceland", CaptionBuilder.Build(noCaption));
        }

        [TestMethod]
        public void CaptionBuilder_StripsOlympusDefaultCaptionAndHandlesMissingAlbumOrNull()
        {
            var olympus = new CSMEngine.ImageSet("u", "OLYMPUS DIGITAL CAMERA", "img.jpg", DateTime.UtcNow, "Family", "2026");
            Assert.AreEqual("Family: 2026", CaptionBuilder.Build(olympus));

            var noAlbum = new CSMEngine.ImageSet("u", "Nice shot", "img.jpg", DateTime.UtcNow, "Misc", "");
            Assert.AreEqual("Misc: Nice shot", CaptionBuilder.Build(noAlbum));

            Assert.AreEqual(string.Empty, CaptionBuilder.Build(null));
        }

        [TestMethod]
        public void InitialImageProvider_LoadsCachedImageAndMetadata()
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), "smugInitialImg_" + Guid.NewGuid().ToString("N"));
            var storageDir = Path.Combine(tempRoot, "current");
            var legacyDir = Path.Combine(tempRoot, "legacy");
            var fallbackPath = Path.Combine(tempRoot, "fallback.jpg");
            Directory.CreateDirectory(storageDir);
            Directory.CreateDirectory(legacyDir);

            try
            {
                WriteSolidJpeg(fallbackPath, Color.Gray, 4, 4);
                WriteSolidJpeg(Path.Combine(storageDir, "3.jpg"), Color.Blue, 12, 10);
                InitialImageProvider.SaveMeta(storageDir, 3, "Travel: Maui: Sunset", showCaptions: true);

                var tile = InitialImageProvider.Build(3, storageDir, legacyDir, doSmartStart: true, fallbackResourceUri: fallbackPath);

                Assert.IsNotNull(tile.Image);
                Assert.AreEqual(12, tile.Image.PixelWidth);
                Assert.AreEqual(10, tile.Image.PixelHeight);
                Assert.AreEqual("Travel: Maui: Sunset", tile.Caption);
                Assert.IsTrue(tile.ShowCaptions);
            }
            finally
            {
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
            }
        }

        [TestMethod]
        public void InitialImageProvider_FallsBackToLegacyDirectoryThenFallbackImage()
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), "smugInitialImg_" + Guid.NewGuid().ToString("N"));
            var storageDir = Path.Combine(tempRoot, "current");
            var legacyDir = Path.Combine(tempRoot, "legacy");
            var fallbackPath = Path.Combine(tempRoot, "fallback.jpg");
            Directory.CreateDirectory(storageDir);
            Directory.CreateDirectory(legacyDir);

            try
            {
                WriteSolidJpeg(fallbackPath, Color.Gray, 6, 4);
                WriteSolidJpeg(Path.Combine(legacyDir, "1.jpg"), Color.Green, 16, 12);

                // Cell 1 missing in storageDir -> falls back to legacyDir (no caption meta)
                var legacyTile = InitialImageProvider.Build(1, storageDir, legacyDir, doSmartStart: true, fallbackResourceUri: fallbackPath);
                Assert.AreEqual(16, legacyTile.Image.PixelWidth);
                Assert.AreEqual(12, legacyTile.Image.PixelHeight);
                Assert.AreEqual(string.Empty, legacyTile.Caption);
                Assert.IsFalse(legacyTile.ShowCaptions);

                // Cell 2 missing everywhere -> falls back to fallbackResourceUri
                var fallbackTile = InitialImageProvider.Build(2, storageDir, legacyDir, doSmartStart: true, fallbackResourceUri: fallbackPath);
                Assert.AreEqual(6, fallbackTile.Image.PixelWidth);
                Assert.AreEqual(4, fallbackTile.Image.PixelHeight);
            }
            finally
            {
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
            }
        }

        [TestMethod]
        public void InitialImageProvider_HandlesCorruptMetadataAndCorruptJpgGracefully()
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), "smugInitialImg_" + Guid.NewGuid().ToString("N"));
            var storageDir = Path.Combine(tempRoot, "current");
            var fallbackPath = Path.Combine(tempRoot, "fallback.jpg");
            Directory.CreateDirectory(storageDir);

            try
            {
                WriteSolidJpeg(fallbackPath, Color.Red, 10, 8);
                // Corrupt image bytes and corrupt metadata JSON
                File.WriteAllBytes(Path.Combine(storageDir, "0.jpg"), new byte[] { 1, 2, 3, 4 });
                File.WriteAllText(Path.Combine(storageDir, "0.json"), "{ not valid json");

                var tile = InitialImageProvider.Build(0, storageDir, null, doSmartStart: true, fallbackResourceUri: fallbackPath);

                Assert.IsNotNull(tile.Image);
                Assert.AreEqual(10, tile.Image.PixelWidth, "Corrupt cached jpg should fall back to fallback image.");
                Assert.AreEqual(string.Empty, tile.Caption);
                Assert.IsFalse(tile.ShowCaptions);
            }
            finally
            {
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
            }
        }
    }
}
