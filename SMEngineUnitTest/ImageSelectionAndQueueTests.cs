using Microsoft.VisualStudio.TestTools.UnitTesting;
using SMEngine;
using SmugMug.NET;
using System;
using System.Collections.Generic;
using System.Linq;

namespace SMEngineUnitTest
{
    [TestClass]
    public class ImageSelectionAndQueueTests
    {
        [TestMethod]
        public void TryGetRandomImage_DoesNotRepeatKeysUntilDictionaryExhausted()
        {
            var engine = new CSMEngine(doStart: false, appname: "unitTestSelection");
            try
            {
                // Populate with video entries so ImageSelectionHelper skips network image download
                const int total = 25;
                for (int i = 0; i < total; i++)
                {
                    engine.ImageDictionary["vid_" + i] = new CSMEngine.ImageSet(
                        "https://photos.smugmug.com/thumb" + i + ".jpg",
                        "Caption " + i,
                        "video_" + i + ".mp4",
                        DateTime.UtcNow,
                        "Trips",
                        "Album1")
                    {
                        IsVideo = true,
                        VideoSource = "https://video.smugmug.com/v" + i + ".mp4"
                    };
                }

                // Mark IsLoadingAlbums1 = true so exhaustion after the 25th item doesn't spawn a network reload
                engine.IsLoadingAlbums1 = true;

                var seenNames = new HashSet<string>();
                for (int i = 0; i < total; i++)
                {
                    var picked = ImageSelectionHelper.TryGetRandomImage(engine);
                    Assert.IsNotNull(picked, $"Draw {i} should return an item.");
                    Assert.IsTrue(seenNames.Add(picked.Name), $"Duplicate item returned before exhaustion: {picked.Name}");
                    Assert.IsTrue(picked.IsVideo);
                }

                Assert.AreEqual(0, engine.ImageDictionary.Count, "All entries should have been moved out of ImageDictionary.");
                Assert.AreEqual(total, engine.PlayedImages.Count, "All entries should be recorded in PlayedImages.");

                // Next draw with empty dictionary returns null cleanly
                Assert.IsNull(ImageSelectionHelper.TryGetRandomImage(engine));
            }
            finally
            {
                engine.shutdown();
            }
        }

        [TestMethod]
        public void TryGetRandomImage_ReturnsNullWhenDictionaryEmpty()
        {
            var engine = new CSMEngine(doStart: false, appname: "unitTestEmpty");
            try
            {
                var result = ImageSelectionHelper.TryGetRandomImage(engine);
                Assert.IsNull(result);
            }
            finally
            {
                engine.shutdown();
            }
        }

        [TestMethod]
        public void ReturnImageToQueue_AndGetImage_PreserveFifoOrderForVideos()
        {
            var engine = new CSMEngine(doStart: false, appname: "unitTestQueue");
            try
            {
                // Ensure not expired during test (active daytime window)
                engine.ManualInterruptExpiration = DateTime.Now;

                var first = new CSMEngine.ImageSet("https://photos.smugmug.com/1.jpg", "first", "v1.mp4", DateTime.UtcNow, "Cat", "Alb")
                {
                    IsVideo = true,
                    VideoSource = "https://video.smugmug.com/v1.mp4"
                };
                var second = new CSMEngine.ImageSet("https://photos.smugmug.com/2.jpg", "second", "v2.mp4", DateTime.UtcNow, "Cat", "Alb")
                {
                    IsVideo = true,
                    VideoSource = "https://video.smugmug.com/v2.mp4"
                };

                engine.ReturnImageToQueue(null); // null-safe no-op
                Assert.AreEqual(0, engine.qSize);

                engine.ReturnImageToQueue(first);
                engine.ReturnImageToQueue(second);
                Assert.AreEqual(2, engine.qSize);

                var out1 = engine.getImage();
                var out2 = engine.getImage();

                Assert.AreEqual("v1.mp4", out1.Name);
                Assert.AreEqual("https://video.smugmug.com/v1.mp4", out1.VideoSource);
                Assert.AreEqual("v2.mp4", out2.Name);
                Assert.AreEqual(0, engine.qSize);
            }
            finally
            {
                engine.shutdown();
            }
        }

        [TestMethod]
        public void GetImage_WhenQueueEmpty_ReturnsEmptyImageSetWithoutThrowing()
        {
            var engine = new CSMEngine(doStart: false, appname: "unitTestEmptyQueue");
            try
            {
                engine.ManualInterruptExpiration = DateTime.Now;
                var img = engine.getImage();

                Assert.IsNotNull(img);
                Assert.IsFalse(img.IsVideo);
            }
            finally
            {
                engine.shutdown();
            }
        }

        [TestMethod]
        public void GetFolder_ExtractsLastSegmentAndHandlesNullUris()
        {
            var engine = new CSMEngine(doStart: false, appname: "unitTestFolder");
            try
            {
                var albumWithFolder = new Album
                {
                    Name = "Beach",
                    Uris = new AlbumUris
                    {
                        Folder = new SmugMugUri { Uri = "/api/v2/folder/user/andy/Vacations/Hawaii" }
                    }
                };
                var albumWithoutUris = new Album { Name = "Orphan", Uris = null };
                var albumWithoutFolder = new Album { Name = "Root", Uris = new AlbumUris { Folder = null } };

                Assert.AreEqual("Hawaii", engine.getFolder(albumWithFolder));
                Assert.AreEqual("", engine.getFolder(albumWithoutUris));
                Assert.AreEqual("", engine.getFolder(albumWithoutFolder));
            }
            finally
            {
                engine.shutdown();
            }
        }

        [TestMethod]
        public void CheckCategoryForAlbums_AndGetAlbums_FilterCorrectly()
        {
            var engine = new CSMEngine(doStart: false, appname: "unitTestCats");
            try
            {
                engine.AllAlbums = new List<Album>
                {
                    new Album { Name = "Maui", Uris = new AlbumUris { Folder = new SmugMugUri { Uri = "/api/v2/folder/user/u/Travel" } } },
                    new Album { Name = "Kyoto", Uris = new AlbumUris { Folder = new SmugMugUri { Uri = "/api/v2/folder/user/u/Travel" } } },
                    new Album { Name = "Christmas", Uris = new AlbumUris { Folder = new SmugMugUri { Uri = "/api/v2/folder/user/u/Family" } } }
                };

                var categories = engine.getCategories();
                CollectionAssert.AreEquivalent(new[] { "Travel", "Family" }, categories);

                Assert.IsTrue(engine.checkCategoryForAlbums("Travel"));
                Assert.IsFalse(engine.checkCategoryForAlbums("NonExistent"));

                var travelAlbums = engine.getAlbums("Travel");
                CollectionAssert.AreEquivalent(new[] { "Maui", "Kyoto" }, travelAlbums);
                Assert.AreEqual(0, engine.getAlbums("NonExistent").Length);
            }
            finally
            {
                engine.shutdown();
            }
        }
    }
}
