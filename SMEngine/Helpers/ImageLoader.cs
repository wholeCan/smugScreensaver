using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using SmugMug.NET;

namespace SMEngine
{
    internal static class ImageLoader
    {
        public static string GetBestImageUrl(CSMEngine engine, ImageSizes imageSize)
        {
            switch (engine.Settings.quality)
            {
                case 0: return imageSize.TinyImageUrl;
                case 1: return imageSize.SmallImageUrl;
                case 2: return imageSize.MediumImageUrl;
                case 3: return imageSize.LargeImageUrl;
                case 4: return imageSize.X3LargeImageUrl;
                case 5: return imageSize.OriginalImageUrl;
                default: return imageSize.MediumImageUrl;
            }
        }

        public static BitmapImage DownloadImage(CSMEngine engine, string url, CancellationToken cancellationToken = default)
        {
            const int maxAttempts = 2;
            const int retryDelayMs = 2000;

            BitmapImage result = null;
            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (attempt > 0)
                {
                    engine.doException($"DownloadImage attempt {attempt} failed, retrying: {url}");
                    cancellationToken.WaitHandle.WaitOne(retryDelayMs);
                    cancellationToken.ThrowIfCancellationRequested();
                }
                result = AttemptDownload(engine, url, cancellationToken);
                if (result != null) break;
            }
            return result;
        }

        private static BitmapImage AttemptDownload(CSMEngine engine, string url, CancellationToken cancellationToken = default)
        {
            var bytesToRead = 2500;
            var image = new BitmapImage();
            try
            {
                if (url != null)
                {
                    var request = WebRequest.Create(new Uri(url, UriKind.Absolute));
                    request.Timeout = 30000; // 30 seconds
                    using (cancellationToken.Register(() => request.Abort()))
                    {
                        try
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var response = (HttpWebResponse)request.GetResponse();
                            if (response.StatusCode != HttpStatusCode.OK)
                            {
                                throw new Exception("image not returned: " + url);
                            }
                            var responseStream = response.GetResponseStream();
                            var reader = new BinaryReader(responseStream);
                            var memoryStream = new MemoryStream();
                            var bytebuffer = new byte[bytesToRead];
                            var bytesRead = reader.Read(bytebuffer, 0, bytesToRead);
                            var sw = new Stopwatch();
                            sw.Start();
                            while (bytesRead > 0)
                            {
                                memoryStream.Write(bytebuffer, 0, bytesRead);
                                bytesRead = reader.Read(bytebuffer, 0, bytesToRead);
                            }
                            sw.Stop();
                            Debug.WriteLine($"Get Image {url} took: {sw.ElapsedMilliseconds}ms.");
                            image.BeginInit();
                            memoryStream.Seek(0, SeekOrigin.Begin);
                            image.StreamSource = memoryStream;
                            image.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                            image.EndInit();
                            memoryStream.Dispose();
                        }
                        catch (WebException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw new OperationCanceledException(cancellationToken);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            engine.doException("DownloadImage inner exception for " + url + ": " + ex.Message);
                            Debug.WriteLine(ex.Message);
                            return null;
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (WebException ex)
            {
                engine.doException(ex.Message);
                Debug.WriteLine(ex.Message);
                return null;
            }
            catch (Exception ex)
            {
                engine.doException(ex.Message);
                Debug.WriteLine(ex.Message);
                Debug.WriteLine(ex.StackTrace);
                return null;
            }
            return image;
        }

        public static string SanitizeFilename(string filename)
        {
            char[] invalidChars = Path.GetInvalidFileNameChars();
            return new string(filename.Select(ch => invalidChars.Contains(ch) ? '_' : ch).ToArray());
        }

        public static async Task LoadImagesForAlbum(CSMEngine engine, Album a, bool singleAlbumMode, int size = 2, CancellationToken cancellationToken = default)
        {
            if (a == null || a.Uris.AlbumImages == null) return;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                Debug.WriteLine("loading album:" + a.Name);
                if (singleAlbumMode)
                {
                    lock (engine.ImageDictionary)
                    {
                        engine.ImageDictionary.Clear();
                    }
                }
                var images = await engine.Api.GetAlbumImagesWithSizes(a, engine.Debug_limit, cancellationToken).ConfigureAwait(false);
                if (images == null)
                {
                    engine.doException("images is null!");
                }
                Debug.WriteLine("loaded " + images.AlbumImages.Count() + " images from album " + a.Name);
                int missingSizes = 0;
                Parallel.ForEach(images.AlbumImages,
                    new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
                    i =>
                    {
                        // Skip just this image if its size block is missing; throwing here would
                        // abort the rest of the album (the Parallel loop stops scheduling new items).
                        if (i == null) return;
                        var sizeEntry = images.ImageSizes.FirstOrDefault(x => x.Key.Contains(i.ImageKey)).Value;
                        var imageSize = sizeEntry?.ImageSizes;
                        if (imageSize == null)
                        {
                            Interlocked.Increment(ref missingSizes);
                            return;
                        }
                        var imageUrl = GetBestImageUrl(engine, imageSize);
                        bool isVideo = false;
                        string videoSource = null;
                        if (!string.IsNullOrEmpty(i.FileName))
                        {
                            //known problem, if file contains a ", then an exception is being thrown as invalid character.
                            var sanitizedFilename = SanitizeFilename(i.FileName);
                            if (sanitizedFilename != i.FileName)
                            {
                                i.FileName = sanitizedFilename;
                            }
                            var ext = System.IO.Path.GetExtension(i.FileName).ToLowerInvariant();
                            if (ext == ".mp4" || ext == ".avi" || ext == ".mov" || ext == ".wmv" || ext == ".mkv")
                            {
                                isVideo = true;
                                if (!string.IsNullOrEmpty(imageSize.VideoUrl1920)) videoSource = imageSize.VideoUrl1920;
                                else if (!string.IsNullOrEmpty(imageSize.VideoUrl1280)) videoSource = imageSize.VideoUrl1280;
                                else if (!string.IsNullOrEmpty(imageSize.VideoUrl960)) videoSource = imageSize.VideoUrl960;
                                else if (!string.IsNullOrEmpty(imageSize.VideoUrl640)) videoSource = imageSize.VideoUrl640;
                                else if (!string.IsNullOrEmpty(imageSize.VideoUrl320)) videoSource = imageSize.VideoUrl320;
                                else if (!string.IsNullOrEmpty(imageSize.VideoUrl200)) videoSource = imageSize.VideoUrl200;
                                else if (!string.IsNullOrEmpty(imageSize.VideoUrl110)) videoSource = imageSize.VideoUrl110;
                                else { isVideo = false; videoSource = imageUrl; }
                            }
                        }
                        if (i.ImageKey != null)
                        {
                            lock (engine.ImageDictionary)
                            {
                                try
                                {
                                    if (!engine.ImageDictionary.ContainsKey(i.ImageKey))
                                    {
                                        var imgSet = new CSMEngine.ImageSet(
                                            imageUrl,
                                            string.IsNullOrEmpty(i.Caption) ? "" : i.Caption,
                                            string.IsNullOrEmpty(i.FileName) ? "" : i.FileName,
                                            i.Date == null ? DateTime.Now : i.Date,
                                            string.IsNullOrEmpty(engine.getFolder(a)) ? "" : engine.getFolder(a),
                                            string.IsNullOrEmpty(a.Name) ? "" : a.Name
                                        );
                                        imgSet.IsVideo = isVideo;
                                        imgSet.VideoSource = videoSource;
                                        engine.ImageDictionary.Add(i.ImageKey, imgSet);
                                    }
                                    else
                                    {
                                        Debug.WriteLine("duplicate image: " + i.ImageKey);
                                    }
                                }
                                catch (ArgumentException ex)
                                {
                                    engine.doException("duplicate image: " + i.FileName + " : " + ex.Message);
                                }
                                catch (Exception ex)
                                {
                                    engine.doException(ex.Message);
                                }
                            }
                        }
                    });
                if (missingSizes > 0)
                {
                    Debug.WriteLine($"album {a.Name}: {missingSizes} of {images.AlbumImages.Count()} images had no size data and were skipped");
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Any failure here drops the whole album from the index. Surface it (it counts toward
                // "Exceptions raised" on the stats page) instead of only writing to Debug output.
                engine.doException($"album {a.Name} failed to index: {ex.Message}");
                Debug.WriteLine($"album {a.Name} failed to index: {ex}");
            }
        }
    }
}
