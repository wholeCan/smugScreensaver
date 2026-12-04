using andyScreenSaver.windows.Helpers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace andyScreenSaverUnitTest
{
    [TestClass]
    public class TileRendererLogicTests
    {
        [TestMethod]
        public void IsTrustedSmugMugUrl_AllowsSmugMugHostsAndRejectsUntrustedOrSpoofedUrls()
        {
            // Trusted SmugMug URLs
            Assert.IsTrue(TileRenderer.IsTrustedSmugMugUrl("https://photos.smugmug.com/video/clip.mp4"));
            Assert.IsTrue(TileRenderer.IsTrustedSmugMugUrl("https://video.smugmug.com/clip.mp4"));
            Assert.IsTrue(TileRenderer.IsTrustedSmugMugUrl("https://cdn.smugmug.com/a/b.mp4"));
            Assert.IsTrue(TileRenderer.IsTrustedSmugMugUrl("http://smugmug.com/clip.mp4"));
            Assert.IsTrue(TileRenderer.IsTrustedSmugMugUrl("HTTPS://PHOTOS.SMUGMUG.COM/CLIP.MP4"));

            // Untrusted / spoofed / invalid URLs
            Assert.IsFalse(TileRenderer.IsTrustedSmugMugUrl(null));
            Assert.IsFalse(TileRenderer.IsTrustedSmugMugUrl(""));
            Assert.IsFalse(TileRenderer.IsTrustedSmugMugUrl("   "));
            Assert.IsFalse(TileRenderer.IsTrustedSmugMugUrl("not-a-uri"));
            Assert.IsFalse(TileRenderer.IsTrustedSmugMugUrl("file:///C:/Windows/win.ini"));
            Assert.IsFalse(TileRenderer.IsTrustedSmugMugUrl("ftp://photos.smugmug.com/clip.mp4"));
            Assert.IsFalse(TileRenderer.IsTrustedSmugMugUrl("https://evil.com/clip.mp4"));
            Assert.IsFalse(TileRenderer.IsTrustedSmugMugUrl("https://smugmug.com.evil.com/clip.mp4"));
            Assert.IsFalse(TileRenderer.IsTrustedSmugMugUrl("https://not-smugmug.com/clip.mp4"));
        }

        [TestMethod]
        public void ComputeMarqueeFontSize_HandlesLetterboxedPillarboxedAndUnknownDimensions()
        {
            // Unknown video dimensions (0, 0) fall back to cellHeight * 3.5% (min 10)
            var unknownSize = TileRenderer.ComputeMarqueeFontSize(0, 0, cellWidth: 640, cellHeight: 400);
            Assert.AreEqual(14, unknownSize); // 400 * 0.035 = 14

            // Very small cell enforces minimum font size of 10
            var tinyCell = TileRenderer.ComputeMarqueeFontSize(0, 0, cellWidth: 100, cellHeight: 100);
            Assert.AreEqual(10, tinyCell);

            // Pillarboxed 1080x1920 vertical video inside a 640x400 cell:
            // displayedHeight = 400, desiredDisplayPx = 14, scaled to source pixels = 14 * (1920 / 400) = 67
            var pillarboxed = TileRenderer.ComputeMarqueeFontSize(1080, 1920, cellWidth: 640, cellHeight: 400);
            Assert.AreEqual(67, pillarboxed);

            // Letterboxed 3840x1080 ultra-wide video inside a 640x400 cell:
            // videoAspect = 3.555 > cellAspect = 1.6 -> displayedHeight = 640 / 3.555 = 180
            // desiredDisplayPx = max(10, 180 * 0.035 = 6.3) = 10 -> scaled = 10 * (1080 / 180) = 60
            var letterboxed = TileRenderer.ComputeMarqueeFontSize(3840, 1080, cellWidth: 640, cellHeight: 400);
            Assert.AreEqual(60, letterboxed);
        }
    }
}
