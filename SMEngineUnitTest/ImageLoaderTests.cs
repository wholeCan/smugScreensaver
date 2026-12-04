using Microsoft.VisualStudio.TestTools.UnitTesting;
using SMEngine;
using SmugMug.NET;
using System.IO;

namespace SMEngineUnitTest
{
    [TestClass]
    public class ImageLoaderTests
    {
        [TestMethod]
        public void SanitizeFilename_ReplacesInvalidCharactersIncludingQuotes()
        {
            var dirty = "IMG_\"vacation\":<2026>|test?.jpg";
            var sanitized = ImageLoader.SanitizeFilename(dirty);

            Assert.AreEqual("IMG__vacation___2026__test_.jpg", sanitized);
            Assert.AreEqual(".jpg", Path.GetExtension(sanitized));
        }

        [TestMethod]
        public void SanitizeFilename_LeavesValidFilenameUntouched()
        {
            const string clean = "2026-12-04_Beach_Photo (1).JPG";
            Assert.AreEqual(clean, ImageLoader.SanitizeFilename(clean));
        }

        [TestMethod]
        public void GetBestImageUrl_SelectsUrlMatchingQualityLevel()
        {
            var engine = new CSMEngine(doStart: false, appname: "unitTestQuality");
            try
            {
                var sizes = new ImageSizes
                {
                    TinyImageUrl = "https://photos.smugmug.com/Ti.jpg",
                    SmallImageUrl = "https://photos.smugmug.com/S.jpg",
                    MediumImageUrl = "https://photos.smugmug.com/M.jpg",
                    LargeImageUrl = "https://photos.smugmug.com/L.jpg",
                    X3LargeImageUrl = "https://photos.smugmug.com/X3.jpg",
                    OriginalImageUrl = "https://photos.smugmug.com/O.jpg"
                };

                engine.Settings.quality = 0;
                Assert.AreEqual(sizes.TinyImageUrl, ImageLoader.GetBestImageUrl(engine, sizes));

                engine.Settings.quality = 1;
                Assert.AreEqual(sizes.SmallImageUrl, ImageLoader.GetBestImageUrl(engine, sizes));

                engine.Settings.quality = 2;
                Assert.AreEqual(sizes.MediumImageUrl, ImageLoader.GetBestImageUrl(engine, sizes));

                engine.Settings.quality = 3;
                Assert.AreEqual(sizes.LargeImageUrl, ImageLoader.GetBestImageUrl(engine, sizes));

                engine.Settings.quality = 4;
                Assert.AreEqual(sizes.X3LargeImageUrl, ImageLoader.GetBestImageUrl(engine, sizes));

                engine.Settings.quality = 5;
                Assert.AreEqual(sizes.OriginalImageUrl, ImageLoader.GetBestImageUrl(engine, sizes));

                // Out-of-range falls back to Medium
                engine.Settings.quality = 99;
                Assert.AreEqual(sizes.MediumImageUrl, ImageLoader.GetBestImageUrl(engine, sizes));
            }
            finally
            {
                engine.shutdown();
            }
        }
    }
}
