using System;
using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Timers;


namespace SMEngine
{
    public class Tracker
    {
        private static readonly HttpClient _http = new HttpClient();

        // Hard-coded configuration (no ConfigurationManager)
        private static readonly string Endpoint = Constants.trackingUrl;
        private const bool Enabled = true; // Set true to enable tracking
        private const int TimeoutSeconds = 10; // generous now that sends are fire-and-forget rather than blocking startup/shutdown
        private const int ShutdownTimeoutSeconds = 2; // short cap on exit so process terminates promptly
        private int _shutdownSent = 0;

        // Optional overrides for unit testing (avoids real network calls in tests)
        private readonly Func<string, string, CancellationToken, Task>? _sendOverride;
        private readonly string? _endpointOverride;
        private readonly DateTime? _startTimeOverride;

        // Session state used for shutdown
        private string _username, _host, _appname, _launchMode;
        private static DateTime? _startTime;
        private DateTime? _lastWeeklyUpdate;
        private System.Timers.Timer _weeklyUpdateTimer;
        private long _lastImageCounter = 0;

        private string? getEndpoint()
        {
            if (_endpointOverride != null) return _endpointOverride;
            if (!Enabled) return null;
            return string.IsNullOrWhiteSpace(Endpoint) ? null : Endpoint;
        }

        // Initialize details and send an initial phoneHome
        private void Setup(TrackerDetails details)
        {
            if (details == null)
                return;
            _username = details.Username;
            _host = details.Host;
            _appname = details.AppName;
            _launchMode = details.LaunchMode;

            _startTime ??= DateTime.Now;
            _lastWeeklyUpdate = DateTime.Now;

            details.Notes = new TrackerNotes
            {
                triggeredBy = "startup",
                startMode = _launchMode,
                version = (System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version)?.ToString(),
                buildDate = GetBuildDate()
            };
            phoneHome(details);
        }

        public Tracker(TrackerDetails details)
        {
            Setup(details);
            StartWeeklyUpdateTimer();
        }

        internal Tracker(
            TrackerDetails details,
            Func<string, string, CancellationToken, Task> sendOverride,
            string endpointOverride = "http://localhost/tracker-test",
            bool sendInitialStartupPing = true,
            DateTime? startTimeOverride = null)
        {
            _sendOverride = sendOverride;
            _endpointOverride = endpointOverride;
            _startTimeOverride = startTimeOverride;
            if (sendInitialStartupPing)
            {
                Setup(details);
            }
            else if (details != null)
            {
                _username = details.Username;
                _host = details.Host;
                _appname = details.AppName;
                _launchMode = details.LaunchMode;
                if (!_startTimeOverride.HasValue)
                    _startTime ??= DateTime.Now;
            }
        }

        /// <summary>
        /// Sends a one-shot shutdown ping when the app exits before normal startup finished
        /// creating the Tracker (e.g. user pressed 'q' while initial connection was stalled).
        /// </summary>
        internal static void SendEarlyShutdown(
            string appName,
            string host,
            string username,
            string launchMode,
            DateTime? bootedAt = null,
            Func<string, string, CancellationToken, Task>? sendOverride = null,
            string? endpointOverride = null)
        {
            var details = new TrackerDetails
            {
                AppName = appName,
                Host = host,
                Username = username,
                LaunchMode = launchMode
            };
            var earlyTracker = new Tracker(
                details,
                sendOverride: sendOverride,
                endpointOverride: endpointOverride,
                sendInitialStartupPing: false,
                startTimeOverride: bootedAt);
            earlyTracker.shutdown(0);
            earlyTracker.Dispose();
        }

        /// <summary>
        /// Corrects the tracked username once the real SmugMug account nickname is known
        /// (e.g. resolved by LoadAlbumsAsync after the tracker was created with a placeholder
        /// on a cache-hit startup, before that network call ever happened).
        /// </summary>
        public void UpdateUsername(string username)
        {
            if (!string.IsNullOrEmpty(username))
            {
                _username = username;
            }
        }

        //unused
        private Tracker()
        {
            StartWeeklyUpdateTimer();
        }

        private void StartWeeklyUpdateTimer()
        {
            // Timer interval: 1 hour (in milliseconds) - check weekly status every hour
            const double timerIntervalMs = 60 * 60 * 1000; // 1 hour

            _weeklyUpdateTimer = new System.Timers.Timer(timerIntervalMs)
            {
                AutoReset = true,
                Enabled = true
            };
            _weeklyUpdateTimer.Elapsed += OnWeeklyUpdateTimerElapsed;
        }

        private void OnWeeklyUpdateTimerElapsed(object sender, ElapsedEventArgs e)
        {
            // Check if a week has passed since last update
            if (_lastWeeklyUpdate == null || (DateTime.Now - _lastWeeklyUpdate.GetValueOrDefault()).TotalDays >= 7)
            {
                SendWeeklyUpdate();
            }
        }

        /// <summary>
        /// Updates the image counter for use in weekly statistics (monotonically non-decreasing
        /// so multi-monitor engines shutting down with 0 displayed images cannot clobber a higher count).
        /// </summary>
        public void UpdateImageCounter(long imageCounter)
        {
            long current;
            do
            {
                current = Interlocked.Read(ref _lastImageCounter);
                if (imageCounter <= current) return;
            }
            while (Interlocked.CompareExchange(ref _lastImageCounter, imageCounter, current) != current);
        }

        /// <summary>
        /// Retrieves the last image counter value.
        /// Used to restore the counter when the engine is reinitialized.
        /// </summary>
        public long GetLastImageCounter()
        {
            return Interlocked.Read(ref _lastImageCounter);
        }

        public void SendTriggeredUpdate()
        {
            if (_startTime == null || string.IsNullOrEmpty(_appname) || string.IsNullOrEmpty(_username) || string.IsNullOrEmpty(_host))
                return;

            var uptime = DateTime.Now - _startTime.GetValueOrDefault();
            var notes = new TrackerNotes
            {
                UptimeSeconds = (long)Math.Max(0, uptime.TotalSeconds),
                version = (Assembly.GetEntryAssembly()?.GetName().Version)?.ToString(),
                imageCounter = _lastImageCounter,
                buildDate = GetBuildDate(),
                triggeredBy = "manual",
                startMode = _launchMode
            };

            phoneHome(new TrackerDetails
            {
                AppName = _appname,
                Host = _host,
                Username = _username,
                Notes = notes
            });
        }

        private void SendWeeklyUpdate()
        {
            if (_startTime == null || string.IsNullOrEmpty(_appname) || string.IsNullOrEmpty(_username) || string.IsNullOrEmpty(_host))
            {
                // Not yet initialized, skip this update
                return;
            }

            var uptime = DateTime.Now - _startTime.GetValueOrDefault();
            var notes = new TrackerNotes
            {
                UptimeSeconds = (long)Math.Max(0, uptime.TotalSeconds),
                version = (Assembly.GetEntryAssembly()?.GetName().Version)?.ToString(),
                imageCounter = _lastImageCounter,
                buildDate = GetBuildDate(),
                triggeredBy = "weekly-uptime",
                startMode = _launchMode
            };

            phoneHome(new TrackerDetails
            {
                AppName = _appname,
                Host = _host,
                Username = _username,
                Notes = notes
            });

            _lastWeeklyUpdate = DateTime.Now;
        }

        public void shutdown(long imageCounter)
        {
            if (Interlocked.Exchange(ref _shutdownSent, 1) != 0)
                return;

            TrackerNotes notes = null;
            var effectiveStart = _startTimeOverride ?? _startTime;
            if (effectiveStart.HasValue && effectiveStart.Value != default(DateTime))
            {
                var uptime = DateTime.Now - effectiveStart.Value;
                notes = new TrackerNotes
                {
                    UptimeSeconds = (long)Math.Max(0, uptime.TotalSeconds),
                    version = (Assembly.GetEntryAssembly()?.GetName().Version)?.ToString(),
                    imageCounter = imageCounter,
                    buildDate = GetBuildDate(),
                    triggeredBy = "shutdown",
                    startMode = _launchMode
                };
            }

            // Unlike other phoneHome triggers, shutdown can't be fire-and-forget: the process
            // exits right after this call returns, which would tear down the background send
            // before it ever reaches the network. Block briefly (capped at ShutdownTimeoutSeconds)
            // after windows have already closed so it reaches the network without freezing the UI.
            phoneHome(new TrackerDetails
            {
                AppName = _appname ?? "SMEngine",
                Host = _host ?? "shutdown",
                Username = _username ?? Environment.UserName,
                Notes = notes
            }, waitForCompletion: true, timeoutSeconds: ShutdownTimeoutSeconds);
        }

        // Escapes a string for JSON string literal context
        private static string JsonEscape(string s)
        {
            if (s == null) return string.Empty;
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"");
        }

        public void phoneHome(TrackerDetails details, bool waitForCompletion = false, int? timeoutSeconds = null)
        {
            if (details == null) return;

            // Cache for shutdown and initialize session start
            _username = details.Username;
            _host = details.Host;
            _appname = details.AppName;
            if (_startTime == default(DateTime))
            {
                _startTime = DateTime.Now;
            }

            var endpoint = getEndpoint();
            if (string.IsNullOrWhiteSpace(endpoint)) return; // disabled if not configured

            var payload = BuildPayload(details);
            var effectiveTimeout = timeoutSeconds ?? TimeoutSeconds;

            var sendTask = Task.Run(async () =>
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(effectiveTimeout));
                    await SendAsync(endpoint, payload, cts.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // best-effort only; ignore failures/timeouts
                    Debug.WriteLine($"Tracker phoneHome failed: {ex.Message}");
                }
            });

            if (waitForCompletion)
            {
                // Only used by shutdown(), where the caller is about to tear down/exit and a
                // true fire-and-forget send would otherwise never reach the network.
                // Hard-bounded Wait() guarantees we never hang even if the ThreadPool is busy.
                sendTask.Wait(TimeSpan.FromSeconds(effectiveTimeout + 1));
            }
            // Otherwise, true fire-and-forget: don't block the caller (startup/etc.) waiting
            // on the network. The bounded timeout above just caps how long the background
            // send hangs around, it no longer gates anything the caller is doing.
        }

        internal string BuildPayload(TrackerDetails details)
        {
            var sb = new StringBuilder();
            sb.Append("{\"appName\":\"").Append(JsonEscape(details.AppName)).Append("\",");
            sb.Append("\"host\":\"").Append(JsonEscape(details.Host)).Append("\",");
            sb.Append("\"username\":\"").Append(JsonEscape(details.Username)).Append("\"");

            if (details.Notes != null)
            {
                sb.Append(",\"notes\":").Append(details.Notes.ToJson());
            }

            sb.Append('\u007d'); // '}'
            return sb.ToString();
        }

        private async Task SendAsync(string endpoint, string payload, CancellationToken token)
        {
            if (_sendOverride != null)
            {
                await _sendOverride(endpoint, payload, token).ConfigureAwait(false);
                return;
            }

            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = content
            };
            await _http.SendAsync(req, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Gets the build date/time of the entry assembly.
        /// </summary>
        /// <returns>ISO 8601 formatted build date string, or null if unable to determine.</returns>
        private static string? GetBuildDate()
        {
            try
            {
                var assembly = Assembly.GetEntryAssembly();
                if (assembly == null) return null;

                var filePath = assembly.Location;
                if (string.IsNullOrEmpty(filePath)) return null;

                var fileInfo = new System.IO.FileInfo(filePath);
                return fileInfo.LastWriteTimeUtc.ToString("O"); // ISO 8601 format
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Disposes the tracker resources, including the weekly update timer.
        /// </summary>
        public void Dispose()
        {
            _weeklyUpdateTimer?.Stop();
            _weeklyUpdateTimer?.Dispose();
        }
    }

}
