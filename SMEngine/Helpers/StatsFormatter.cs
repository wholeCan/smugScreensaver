using System;
using System.Reflection;
using System.Text;
using System.Linq;

namespace SMEngine
{
    internal static class StatsFormatter
    {
        public static string Build(CSMEngine engine, bool showMenu)
        {
            var msg = new StringBuilder();
            var debugOn =
#if DEBUG
                true;
#else
                false;
#endif
            msg.AppendLine("Time: " + DateTime.Now.ToShortDateString() + ", " + DateTime.Now.ToLongTimeString());
            msg.AppendLine("Running since " +
                CSMEngine.TimeBooted.ToShortDateString() +
                " : " +
                CSMEngine.TimeBooted.ToShortTimeString());

            msg.AppendLine("Uptime: " + DateTime.Now.Subtract(CSMEngine.TimeBooted).ToString());

            lock (engine.ImageDictionary)
            {
                msg.AppendLine("Images: " + engine.ImageDictionary.Values.Count(v => v != null && !v.IsVideo));
                msg.AppendLine("Videos: " + engine.ImageDictionary.Values.Count(v => v != null && v.IsVideo));
            }
            msg.AppendLine("Albums: " + engine.AllAlbums.Count);
            msg.AppendLine("Images shown: " + engine.ImageCounter);
            msg.AppendLine("Video muted: " + engine.isDefaultMute().ToString());
            msg.AppendLine("Images deduped: " + engine.PlayedImages.Count);
            msg.AppendLine("Queue depth: " + engine.qSize);
            msg.AppendLine("Queue max: " + engine.MaximumQ + " (" + engine.AvailableMemoryMB + " MB free)");
            msg.AppendLine("Image size: " + engine.Settings.quality);
            msg.AppendLine("Time between images: " + engine.getTimeSinceLast());
            msg.AppendLine("Exceptions raised: " + engine.ExceptionsRaised);
            msg.AppendLine("Throttled: " + SmugMug.NET.SmugMugAPI.ThrottledCount + " times");
            msg.AppendLine("index phases: albums " + engine.AlbumListSeconds.ToString("0.0") + " s, images " + engine.ImageFetchSeconds.ToString("0.0") + " s");
            msg.AppendLine("api time (all threads): http " + SmugMug.NET.SmugMugAPI.HttpSeconds.ToString("0.0") + " s, parse " + SmugMug.NET.SmugMugAPI.ParseSeconds.ToString("0.0") + " s, data " + SmugMug.NET.SmugMugAPI.ResponseMegabytes.ToString("0.0") + " MB");
            if (engine.IndexLoading)
            {
                msg.AppendLine("index loading: " + engine.IndexLoadSeconds.ToString("0.0") + " seconds so far");
            }
            else if (engine.IndexLoadSeconds >= 0)
            {
                msg.AppendLine("index loaded in " + engine.IndexLoadSeconds.ToString("0.0") + " seconds");
            }
            else
            {
                msg.AppendLine("index: not loaded yet");
            }
            msg.AppendLine("Reloaded albums: " + engine.RestartCounter + " times.");
            msg.AppendLine("Image cache expires: " + (engine.CacheExpiresAtUtc.HasValue
                ? engine.CacheExpiresAtUtc.Value.ToLocalTime().ToString("g")
                : "none"));
            var proc = System.Diagnostics.Process.GetCurrentProcess();
            msg.AppendLine("Memory: " + proc.WorkingSet64 / (1024 * 1024) + " MB  Peak: " + proc.PeakPagedMemorySize64 / (1024 * 1024) + " MB  Peak virtual: " + proc.PeakVirtualMemorySize64 / (1024 * 1024) + " MB");
            msg.AppendLine("Schedule: " + engine.Settings.startTime.ToString() + " - " + engine.Settings.stopTime.ToString());
            msg.AppendLine("Version: " + (Assembly.GetEntryAssembly()?.GetName().Version).ToString());
#if DEBUG
            msg.AppendLine("Build: Debug");
#else
            msg.AppendLine("Build: Release");
#endif
            msg.AppendLine("Built: " + engine.RetrieveLinkerTimestamp());
            if (showMenu)
            {
                msg.AppendLine("Menu:");
                msg.AppendLine("\ts: show or hide stats");
                msg.AppendLine("\tw: toggle window controls");
                msg.AppendLine("\tm: toggle mute");
                msg.AppendLine("\tr: reload library");
                msg.AppendLine("\tt: send telemetry update");
                msg.AppendLine("\tCtrl+U: upgrade app");
                msg.AppendLine("\tEnter: refresh all images");
                msg.AppendLine("\tp: pause slideshow");
                msg.AppendLine("\t<- or ->: show next photo");
                msg.AppendLine("\tESC or Q: exit program");
            }
            engine.LastImageRequested = DateTime.Now;
            return msg.ToString().TrimEnd();
        }
    }
}
