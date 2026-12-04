using Microsoft.Win32;  //registry.
using SmugMug.NET;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Configuration;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;


namespace SMEngine
{

    public partial class CSMEngine : IDisposable
    {
        private bool _disposed = false;
        private int _disposedFlag = 0;
        private readonly CancellationTokenSource _cancellationTokenSource = new CancellationTokenSource();
        internal bool IsCancellationRequested => _cancellationTokenSource.IsCancellationRequested;
        private readonly DateTime _timeStarted = DateTime.Now;
        private static readonly DateTime _timeBooted = DateTime.Now;

        private readonly Dictionary<String, ImageSet> _imageDictionary;
        private long _imageCounter = 0;
        private readonly object _imageCounterLock = new object();

        private SmugMugAPI api = null;
        private User _user = null;
        private System.Data.DataTable galleryTable;
        private List<Album> _allAlbums;
        private readonly object _allAlbumsLock = new object();
        private readonly Queue<ImageSet> _imageQueue;
        private readonly object _imageQueueLock = new object();
        private int _lastKnownAlbumCount = 0;  // Track album count from last load for change detection        

        private const int absoluteMaxQ = 20;  // upper bound; reduced dynamically under memory pressure
        private const int absoluteMinQ = 5;   // floor when memory is low
        private const int minQ = 2; //2, to allow some time to download albums before getting to 0.

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        private static long _cachedAvailableMemoryMB = long.MaxValue;
        private static DateTime _lastMemoryCheck = DateTime.MinValue;
        private static readonly TimeSpan _memoryCheckInterval = TimeSpan.FromSeconds(5);

        private static long GetAvailableMemoryMB()
        {
            if (DateTime.Now - _lastMemoryCheck < _memoryCheckInterval)
                return _cachedAvailableMemoryMB;
            try
            {
                var memStatus = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX)) };
                if (GlobalMemoryStatusEx(ref memStatus))
                    _cachedAvailableMemoryMB = (long)(memStatus.ullAvailPhys / (1024UL * 1024UL));
            }
            catch { }
            _lastMemoryCheck = DateTime.Now;
            return _cachedAvailableMemoryMB;
        }

        private static int GetDynamicMaxQueue()
        {
            var availableMB = GetAvailableMemoryMB();
            if (availableMB > 1000) return absoluteMaxQ;   // >1 GB free  → 20
            if (availableMB > 500)  return 15;             // >500 MB free → 15
            if (availableMB > 250)  return 10;             // >250 MB free → 10
            return absoluteMinQ;                           // low memory   → 5
        }
        private volatile bool running = false;


#if (DEBUG) //max albums to pull
        private readonly int debug_limit = 50;
#else
        private int debug_limit = 5000000;
#endif

        private authEnvelope _envelope;
        private int exceptionsRaised = 0;

        #region NEW AUTH STUFF 2022

        const string CONSUMERTOKEN = "SmugMugOAuthConsumerToken";
        const string ACCESSTOKEN = "SmugmugOauthAccessToken";
        const string ACCESSTOKENSECRET = "SmugmugOauthAccessTokenSecret";

        private DateTime lastImageRequested = DateTime.Now;

        private int restartCounter = 0;
        private void rePullAlbums()
        {
            RestartCounter++;
            loadAllImages();
        }

        public void RePullAlbumsSafe()
        {
            rePullAlbums();
        }

        /// <summary>
        /// Nightly maintenance check. Defers entirely to the image dictionary cache: if it's
        /// still within its TTL, does nothing (no network call at all - the cache is trusted
        /// as-is). Only once the cache has expired does this trigger a real reload, which goes
        /// through the normal loadAllImages() path (login, album fetch, cache refresh).
        /// Returns true if a reload was triggered.
        /// </summary>
        public Task<bool> CheckAndReloadIfChangedAsync()
        {
            try
            {
                if (!Loggedin || IsLoadingAlbums1)
                {
                    logMsg("Not logged in or already loading, skipping nightly cache check");
                    return Task.FromResult(false);
                }

                if (_cacheExpiresAtUtc.HasValue && DateTime.UtcNow < _cacheExpiresAtUtc.Value)
                {
                    logMsg($"Image cache still valid until {_cacheExpiresAtUtc.Value.ToLocalTime()}; skipping nightly reload.");
                    return Task.FromResult(false);
                }

                logMsg("Image cache expired (or unknown); triggering nightly reload.");
                RePullAlbumsSafe();
                return Task.FromResult(true);
            }
            catch (Exception ex)
            {
                doException($"Error during nightly cache check: {ex.Message}");
                logMsg($"CheckAndReloadIfChangedAsync failed: {ex.Message}");
                return Task.FromResult(false);
            }
        }

        private Task SetupJobAsync()
        {
# if(DEBUG) // time of day to reset.
            var frequencyMinutes = 24.0 * 60.0;/// 24; //24 = 1 per day.  1 = 1 per hour
            var startHour = 2;// DateTime.Now.Hour;
            var startMinute = 15;// DateTime.Now.Minute + 1;
#else
            var frequencyMinutes = 24.0 * 60;// run once per day
            var startHour = 2;
            var startMinute = 15;
#endif

          /**
           TaskScheduler.Instance.ScheduleTask(startHour, startMinute, frequencyMinutes,  //run at 2:15a daily
               () =>
               {
                  // AppOpenCloseLogger.Log("scheduled task execution");
                   logMsg("reloading library!!!");
                   rePullAlbums();
                   //do the thing!
               });
          */

            return Task.CompletedTask;
        }

        public string getTimeSinceLast()
        {
            var timeSince = DateTime.Now.Subtract(LastImageRequested);
            return timeSince.TotalSeconds.ToString("0.00");
        }

        public string getRuntimeStatsInfo(bool showMenu = true)
        {
            return StatsFormatter.Build(this, showMenu);
        }

        internal DateTime RetrieveLinkerTimestamp()
        {
            Assembly assembly = Assembly.GetExecutingAssembly();
            AssemblyName assemblyName = assembly.GetName();

            const int PeHeaderOffset = 60;
            const int LinkerTimestampOffset = 8;

            byte[] buffer = new byte[2048];

            using (System.IO.FileStream fileStream = new System.IO.FileStream(assembly.Location, System.IO.FileMode.Open, System.IO.FileAccess.Read))
            {
                fileStream.Read(buffer, 0, 2048);
            }

            int offset = BitConverter.ToInt32(buffer, PeHeaderOffset);
            int secondsSince1970 = BitConverter.ToInt32(buffer, offset + LinkerTimestampOffset);
            DateTime epochTime = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            DateTime buildDate = epochTime.AddSeconds(secondsSince1970);

            return buildDate.ToLocalTime();
        }

        public authEnvelope getCode()
        {
            return AuthHelper.ReadTokensFromRegistry();
        }

        private static SmugMugAPI AuthenticateUsingAnonymous()
        {
            return AuthHelper.AuthenticateUsingAnonymous();
        }
        private static string fetchKey(string key)
        {
            string consumerSecret = null;
            Configuration config = ConfigurationManager.OpenExeConfiguration(ConfigurationUserLevel.None);
            var keySetting = config.AppSettings.Settings[key];
            if (keySetting != null)
            {
                consumerSecret = keySetting.Value;
            }
            if (String.IsNullOrEmpty(consumerSecret))
            {
                return null;
            }
            return consumerSecret;
        }

        public static void writeAuthTokens(authEnvelope envelope)
        {
            AuthHelper.WriteTokensToRegistry(envelope);
        }
        public static SmugMugAPI AuthenticateUsingOAuth(authEnvelope envelope)
        {
            return AuthHelper.AuthenticateUsingOAuth(envelope);
        }

        public authEnvelope AuthenticateUsingOauthNewConnection_part1(authEnvelope envelope)
        {
            var tokens = AuthHelper.GenerateOAuthAccessToken_UI_PART1(envelope.consumerToken, envelope.consumerSecret);
            tokens.consumerToken = envelope.consumerToken;
            tokens.consumerSecret = envelope.consumerSecret;

            return tokens;
        }
        public bool AuthenticateUsingOauthNewConnection_part2(authEnvelope tokens, string six)
        {
            var token = AuthHelper.GenerateOAuthAccessToken_UI_PART2(tokens, six);

            tokens.token = token.AccessToken;
            tokens.tokenSecret = token.AccessTokenSecret;
            writeAuthTokens(tokens);
            SmugMugAPI apiOAuth = new SmugMugAPI(LoginType.OAuth, token);
            Api = apiOAuth;
            Loggedin = true;
            return true;
        }

        public void logout()
        {
            var a = new authEnvelope("", "", "", "");
            writeAuthTokens(a);
        }

        //fire off the web request to authenticate
        // moved to AuthHelper

        //assuming part 1 fired, input the sixDigitCode - and complete authentication
        // moved to AuthHelper
#endregion

        private loginInfo _login;
        private readonly Random _random = new Random();
        private readonly object _randomLock = new object();
        string _appName = null;
        private static int _engineStarted = 0;
        private static int _trackerShutdownCalled = 0;
        private static string _lastAppName = null;
        private static string _lastLaunchMode = "screensaver";

        public CSMEngine(bool doStart, string appname)
        {

            _appName = appname;
            _lastAppName = appname;
            Interlocked.Exchange(ref _engineStarted, 1);
           

            _imageQueue = new Queue<ImageSet>();
            GalleryTable = new System.Data.DataTable();
            _imageDictionary = new Dictionary<string, ImageSet>();  //image id, and url
            PlayedImages = new Dictionary<string, ImageSet>();
            GalleryTable.Columns.Add(new System.Data.DataColumn("Category", typeof(string)));
            GalleryTable.Columns.Add(new System.Data.DataColumn("Album", typeof(string)));
            _allAlbums = new List<Album>();
            Settings = new CSettings();
            Login = new loginInfo();

         

            loadConfiguration();
            if (doStart)
            {
                start();
            }
            _ = SetupJobAsync();

           
        }
        private CSMEngine() : this(true, "smEngine")
        {

        }

    

        CSettings _settings;
        public void setSettings(CSettings set)
        {
            Settings = set;
        }

        public bool checkCategoryForAlbums(string category)
        {
            //we are checking to see if there are any albums in this category
            lock (_allAlbumsLock)
            {
                var albums = _allAlbums.FirstOrDefault(x => getFolder(x).Equals(category));
                if (albums == null)
                {
                    logMsg("albums was returned as false for some reason");
                    return false;
                }
                return true;
            }
        }

        public void saveConfiguration()
        {
            saveGalleries();
            saveSettings();
        }
        
        public static bool WriteRegistryValue(string KeyName, object Value)
        {
            if (Value == null)
                return false;
            try
            {
                return RegistryHelper.WriteString(KeyName, Value.ToString());
            }
            catch (Exception e)
            {
                logMsg(e.Message);
                //doException(e.Message);
                return false;
            }
        }
        private static string ReadRegistryValue(string KeyName, string defValue)
        {
            return RegistryHelper.ReadString(KeyName, defValue);
        }

        private static int salt = 0xbad7eed;


        public void saveSettings()
        {
            WriteRegistryValue("quality", Settings.quality.ToString());
            WriteRegistryValue("Speed_S", Settings.speed_s.ToString());
            WriteRegistryValue("LoadAll", Settings.load_all ? 1.ToString() : 0.ToString());
            WriteRegistryValue("ShowInfo", Settings.showImageCaptions ? 1.ToString() : 0.ToString());

            WriteRegistryValue("gridH", Settings.gridHeight.ToString());
            WriteRegistryValue("gridW", Settings.gridWidth.ToString());
            WriteRegistryValue("borderT", Settings.borderThickness.ToString());

        }
        public void loadSettings()
        {
            try
            {
                Settings.quality = Int32.Parse(ReadRegistryValue("quality", "2"));
#if (DEBUG) //use custom speed setting
                Settings.speed_s = 6;
#else
                Settings.speed_s = Int32.Parse(ReadRegistryValue("Speed_S", "5"));
#endif
                var loadAll = Int32.Parse(ReadRegistryValue("LoadAll", "1"));
                var showImageCaptions = Int32.Parse(ReadRegistryValue("ShowInfo", "1"));
                Settings.load_all = loadAll == 1 ? true : false;
                Settings.showImageCaptions = showImageCaptions == 1 ? true : false;

                Settings.gridHeight = Int32.Parse(ReadRegistryValue("gridH", "3"));
                Settings.gridWidth = Int32.Parse(ReadRegistryValue("gridW", "4"));
                Settings.borderThickness = Int32.Parse(ReadRegistryValue("borderT", "1"));
            }
            catch (Exception ex)
            {
                doException(ex.Message);
                logMsg(ex.Message);
                Settings = new CSettings();
            }
        }
        public CSettings settings
        {
            get
            {
                return Settings;
            }
        }
        
        public loginInfo getLogin()
        {
            return Login;
        }
        private void loadGalleries()
        {
            int galleries_present = 0;
            try
            {
                galleries_present = Int32.Parse(ReadRegistryValue("GalleryCount", "12"));
            }
            catch (Exception ex)
            {
                logMsg(ex.Message);
                doException(ex.Message);
                galleries_present = 0;

            }
            for (int i = 0; i < galleries_present; i++)
            {
                var g = new GalleryEntry();
                g.category = ReadRegistryValue("Cat_" + i.ToString(), "def");
                g.gallery = ReadRegistryValue("Gal_" + i.ToString(), "def");
                if (g.category != "def" && g.category != null)
                {
                    addGallery(g.category, g.gallery);
                }
                else
                {
                    logMsg("Skipping default category!");
                }
            }


        }
        private void saveGalleries()
        {
            int galleries_present = GalleryTable.Rows.Count;
            WriteRegistryValue("GalleryCount", galleries_present.ToString());
            for (int i = 0; i < galleries_present; i++)
            {
                var g = new GalleryEntry();
                g.category = GalleryTable.Rows[i].ItemArray[0].ToString();
                g.gallery = GalleryTable.Rows[i].ItemArray[1].ToString();
                WriteRegistryValue("Cat_" + i.ToString(), g.category);
                WriteRegistryValue("Gal_" + i.ToString(), g.gallery);

            }
        }

        private void loadConfiguration()
        {
            int.TryParse(fetchKey("startTime"), out Settings.startTime);
            int.TryParse(fetchKey("stopTime"), out Settings.stopTime);
            var muteStr = fetchKey("defaultMute");
            if (!string.IsNullOrEmpty(muteStr))
                bool.TryParse(muteStr, out defaultMute);

            // Load excluded folder keywords from config
            var excludedStr = fetchKey("ExcludedFolders");
            if (!string.IsNullOrWhiteSpace(excludedStr))
                Settings.excludedFolders = excludedStr.Split(',')
                    .Select(s => s.Trim())
                    .Where(s => s.Length > 0)
                    .ToList();

            loadGalleries();
            loadSettings();
        }
        public void addGallery(string cat, string gal)
        {
            GalleryTable.Rows.Add(cat, gal);
        }

        public string[] getCategoriesAsync()
        {
            // Return unique category names based on currently loaded albums
            return getCategories();
        }

        bool gettingCategories = false;

        public string[] getCategories()
        {
            var categories = new List<string>();
            try
            {
                GettingCategories = true;
                lock (_allAlbumsLock)
                {
                    foreach (var album in _allAlbums)
                    {
                        var folder = getFolder(album);
                        if (!string.IsNullOrEmpty(folder) && !categories.Contains(folder))
                        {
                            categories.Add(folder);
                        }
                    }
                }
            }
            finally
            {
                GettingCategories = false;
            }
            return categories.ToArray();
        }


        public string getFolder(Album album)
        {
            if (album.Uris == null || album.Uris.Folder == null)
            {
                logMsg("album is null!");
                return "";
            }
            var fullPath = album.Uris.Folder.Uri.ToString();
            var category = fullPath.Substring(fullPath.LastIndexOf('/') + 1);
            return category;
        }

        public string[] getAlbums(string category)
        {
            var catAlbums = new List<string>();
            lock (_allAlbumsLock)
            {
                foreach (Album album in _allAlbums)
                {
                    if (getFolder(album).Equals(category))
                    {
                        catAlbums.Add(album.Name);
                    }
                }
            }
            return catAlbums.ToArray();
        }
        public void addAllAlbums()
        {
            GalleryTable.Clear();
            lock (_allAlbumsLock)
            {
                foreach (Album a in _allAlbums)
                {
                    addGallery(getFolder(a), a.Name);
                }
            }
        }

        public void addAllAlbums(string byCategoryName)
        {
            lock (_allAlbumsLock)
            {
                var albums = _allAlbums.Where(x => getFolder(x) == byCategoryName);
                foreach (var a in albums)
                {
                    addGallery(getFolder(a), a.Name);
                }
            }
        }

        private bool _loggedin = false;
        public bool checkLogin(authEnvelope e)
        {
            return Loggedin;
        }

        public bool login(authEnvelope envelope)
        {
            Envelope = envelope;

            try
            {
                Loggedin = false;
                if (Api != null) return true;
                Api = AuthenticateUsingOAuth(envelope);
               
                if (Api == null)
                    return false;
                Loggedin = true; // used for thread control.
                //note: the old login would also load albums and load the user, it's not clear we want to do this yet.
                return true;
            }
            catch (Exception ex)
            {
                doException("login: " + ex.Message);
                return false;
            }
        }

        public void shutdown()
        {
            Dispose();
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _disposedFlag, 1) != 0)
                return;

            if (disposing)
            {
                // Request cancellation of all background work and in-flight HTTP requests.
                try { _cancellationTokenSource?.Cancel(); } catch { }

                // Stop background loops. Both imageCollectionThread and TAlbumLoad are
                // IsBackground = true, so do NOT block the UI thread with Thread.Join here.
                Running = false;

                // Preserve the latest image counter on the shared tracker. The tracker
                // itself is flushed once at app exit via ShutdownTracker() so closing
                // multiple monitor windows or reinitializing the engine never blocks the
                // UI thread or sends duplicate shutdown pings.
                tracker?.UpdateImageCounter(ImageCounter);

                // Clear queued bitmaps under lock so memory is reclaimed promptly on reinit.
                // Avoid clearing _imageDictionary / disposing _cancellationTokenSource while
                // background threads are unwinding cancellation.
                lock (_imageQueueLock)
                {
                    _imageQueue?.Clear();
                }
            }

            _disposed = true;
        }

        /// <summary>
        /// Flushes and disposes the shared process-wide tracker once on application exit.
        /// Call after all windows have closed so the brief bounded HTTP send never freezes the UI.
        /// If the user exited during startup before the tracker finished initializing, sends an
        /// early-shutdown ping so startup problems are still visible in telemetry.
        /// </summary>
        public static void ShutdownTracker()
        {
            if (Interlocked.Exchange(ref _trackerShutdownCalled, 1) != 0)
                return;

            var t = tracker;
            if (t != null)
            {
                try
                {
                    t.shutdown(t.GetLastImageCounter());
                    t.Dispose();
                }
                catch (Exception ex)
                {
                    logMsg($"ShutdownTracker failed: {ex.Message}");
                }
                return;
            }

            if (Volatile.Read(ref _engineStarted) != 0)
            {
                try
                {
                    var fallbackUser = ReadRegistryValue("LastAuthenticatedNickName", null);
                    if (string.IsNullOrEmpty(fallbackUser))
                        fallbackUser = Environment.UserName;
                    Tracker.SendEarlyShutdown(
                        _lastAppName ?? "andyScreenSaver",
                        Dns.GetHostName(),
                        fallbackUser,
                        _lastLaunchMode,
                        bootedAt: _timeBooted);
                }
                catch (Exception ex)
                {
                    logMsg($"ShutdownTracker early-shutdown failed: {ex.Message}");
                }
            }
        }

        private static Tracker tracker = null;

        /// <summary>
        /// Gets the tracker instance (persists across engine reinitializations).
        /// </summary>
        public static Tracker GetTracker()
        {
            return tracker;
        }

        /// <summary>
        /// Resolves the real SmugMug account nickname to report to the tracker, waiting on
        /// the network if needed rather than guessing at some other identity. An explicit,
        /// non-"MY_NAME" entry is already a real account name and needs no lookup. "MY_NAME"
        /// (the authenticated user) requires a lightweight GetAuthenticatedUser() call - login
        /// has already completed by this point, so this is just a small user-info request, not
        /// the full album load the image-dictionary cache normally lets us skip.
        /// </summary>
        private string ResolveTrackerUsername(string[] usernames, CancellationToken cancellationToken = default)
        {
            var first = usernames?.FirstOrDefault();
            if (string.IsNullOrEmpty(first)) return null;
            if (first != @"MY_NAME") return first;

            try
            {
                var user = Api.GetAuthenticatedUser(cancellationToken).GetAwaiter().GetResult();
                if (!string.IsNullOrEmpty(user?.NickName))
                {
                    WriteRegistryValue("LastAuthenticatedNickName", user.NickName);
                    return user.NickName;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logMsg($"ResolveTrackerUsername: failed to resolve authenticated username: {ex.Message}");
            }
            // Live lookup failed (e.g. transient network issue); fall back to the last one
            // we successfully resolved rather than giving up entirely.
            return ReadRegistryValue("LastAuthenticatedNickName", null);
        }

        private async Task LoadAlbumsAsync(string userNickName = null, CancellationToken cancellationToken = default)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (userNickName != null)
                {
                    User = await Api.GetUser(userNickName, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    User = await Api.GetAuthenticatedUser(cancellationToken).ConfigureAwait(false);
                    // Persist the resolved SmugMug account name so a later cache-hit startup
                    // (which skips this network call entirely) can still identify the account
                    // to the tracker without guessing at some other, unrelated username.
                    WriteRegistryValue("LastAuthenticatedNickName", User.NickName);
                }

                // Different app names depending on mode
                if (_appName == null)
                {
                    _appName =  IsConfigurationMode ? "slideshowConfig" : "andyScreenSaver";//Assembly.GetExecutingAssembly().GetName().Name;
                }

                if (tracker == null)
                {
                    // Normally created up front in loadAllImages() (before the image-dictionary
                    // cache check); this is just a fallback for other callers of LoadAlbumsAsync.
                    tracker = new Tracker(new TrackerDetails { AppName = _appName, Host = Dns.GetHostName(), Username = User.NickName, LaunchMode = _launchMode });
                }
                else
                {
                    // Tracker was already created (possibly with a placeholder/registry-cached
                    // username if this is the first run since that fallback was added). Now
                    // that the real account nickname is known, correct it.
                    tracker.UpdateUsername(User.NickName);
                }

                var albums = await Api.GetAlbums(User, Debug_limit, cancellationToken).ConfigureAwait(false);
                logMsg("returned albums: " + albums.Count());
                lock (_allAlbumsLock)
                {
                    _allAlbums.AddRange(albums.Take(Debug_limit));
                }


            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                doException(ex.Message);
                logMsg($"LoadAlbumsAsync failed: {ex.Message}");
            }
        }


        public int qSize
        {
            get
            {
                lock (_imageQueueLock)
                {
                    return _imageQueue.Count;
                }
            }
        }

        //public static DateTime TimeStarted { get => timeStarted; set => timeStarted = value; }

        public static DateTime TimeBooted => _timeBooted;

        public Dictionary<string, ImageSet> ImageDictionary => _imageDictionary;

        public long ImageCounter
        {
            get
            {
                lock (_imageCounterLock)
                {
                    return _imageCounter;
                }
            }
            set
            {
                lock (_imageCounterLock)
                {
                    _imageCounter = value;
                }
            }
        }
        public SmugMugAPI Api { get => api; set => api = value; }
        public User User { get => _user; set => _user = value; }
        public DataTable GalleryTable { get => galleryTable; set => galleryTable = value; }
        public List<Album> AllAlbums
        {
            get
            {
                lock (_allAlbumsLock)
                {
                    return _allAlbums;
                }
            }
            set
            {
                lock (_allAlbumsLock)
                {
                    _allAlbums = value;
                }
            }
        }

        public Queue<ImageSet> ImageQueue => _imageQueue;

        public int MaximumQ => GetDynamicMaxQueue();
        public long AvailableMemoryMB => GetAvailableMemoryMB();

        public static int MinQ => minQ;

        public bool Running { get => running; set => running = value; }

        public int Debug_limit => debug_limit;

        public authEnvelope Envelope { get => _envelope; set => _envelope = value; }
        public int ExceptionsRaised { get => exceptionsRaised; set => exceptionsRaised = value; }

        public static string CONSUMERTOKEN1 => CONSUMERTOKEN;

        public static string ACCESSTOKEN1 => ACCESSTOKEN;

        public static string ACCESSTOKENSECRET1 => ACCESSTOKENSECRET;

        public DateTime LastImageRequested { get => lastImageRequested; set => lastImageRequested = value; }
        public int RestartCounter { get => restartCounter; set => restartCounter = value; }
        public loginInfo Login { get => _login; set => _login = value; }
        public Random R => _random;
        public CSettings Settings { get => _settings; set => _settings = value; }
        public static int Salt { get => salt; set => salt = value; }
        public bool GettingCategories { get => gettingCategories; set => gettingCategories = value; }
        public bool Loggedin { get => _loggedin; set => _loggedin = value; }
        public ThreadStart Ts { get => ts; set => ts = value; }
        public Thread imageCollectionThread { get => t; set => t = value; }
        public ThreadStart TsAlbumLoad { get => tsAlbumLoad; set => tsAlbumLoad = value; }
        public Thread TAlbumLoad { get => tAlbumLoad; set => tAlbumLoad = value; }
        public DateTime? TimeWentBlack { get => timeWentBlack; set => timeWentBlack = value; }
        public bool Expired { get => expired; set => expired = value; }
        public double W { get => w; set => w = value; }
        public double H { get => h; set => h = value; }
        public List<ImageSet> AllImages { get => _allImages; set => _allImages = value; }
        public bool IsLoadingAlbums1 { get => isLoadingAlbums; set => isLoadingAlbums = value; }
        public Dictionary<string, ImageSet> PlayedImages { get => playedImages; set => playedImages = value; }

        private static void logMsg(string msg)
        {
            Debug.WriteLine(DateTime.Now.ToLongTimeString() + ": " + msg);
        }
      

        // Backing field for PlayedImages
        private Dictionary<string, ImageSet> playedImages = new Dictionary<string, ImageSet>();

        private void runImageCollection()
        {
            if (Running == false)
            {
                Running = true;
                bool refillQueue = true;
                var cancellationToken = _cancellationTokenSource.Token;

                while (Running && !cancellationToken.IsCancellationRequested)
                {
                    if (qSize < MinQ)
                    {
                        refillQueue = true;
                    }

                    if (refillQueue && qSize < MaximumQ)
                    {
                        try
                        {
                            if (!screensaverExpired())  //new test, ensuring not pulling image while asleep
                            {
                                var imageSet = getRandomImage(cancellationToken);
                                if (imageSet != null && refillQueue)
                                {
                                    lock (_imageQueueLock)
                                    {
                                        _imageQueue.Enqueue(imageSet);
                                        logMsg($"Image queue depth: {_imageQueue.Count}");
                                    }
                                }
                            }
                            else
                            {//wait for thread to wake up!
                                logMsg("Sleeping while waiting to wake up");
                                try
                                {
                                    cancellationToken.WaitHandle.WaitOne(5000);
                                }
                                catch (OperationCanceledException)
                                {
                                    break;
                                }
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                        catch (Exception ex)
                        {
                            doException(ex.Message);
                            logMsg($"runImageCollection error: {ex.Message}");
                            Running = false;
                            logMsg("Invalid login");
                        }
                    }
                    else
                    {
                        refillQueue = false;
                    }

                    try
                    {
                        cancellationToken.WaitHandle.WaitOne(50);//don't overrun processor.
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
                Running = false;//reset if stopped for any reason.
            }
        }
        ThreadStart ts = null;
        Thread t = null;

        ThreadStart tsAlbumLoad = null;
        Thread tAlbumLoad = null;

        private int userNameListSize = 0;
        private string[] fetchUsersToLoad()
        {
            var usernameList = fetchKey("UserNameList");
            Debug.Assert(!string.IsNullOrEmpty(usernameList));
            if (usernameList == null)
            {
                usernameList = @"MY_NAME";
            }
            var list = usernameList.Split(',').Select(u => u.Trim()).ToArray();
            userNameListSize = list.Count();
            return list;
        }
        private void start()
        {
            try
            {
                Envelope = getCode();
            }
            catch (Exception ex)
            {
                logMsg($"start: Failed to get code: {ex.Message}");
                return;
            }
            if (TAlbumLoad == null)
            {
                TsAlbumLoad = new ThreadStart(loadAllImages);
                TAlbumLoad = new Thread(TsAlbumLoad)
                {
                    IsBackground = true
                };
                TAlbumLoad.Start();
            }
            //System.Threading.Thread.Sleep(50);//experimental.
            if (imageCollectionThread == null)
            {
                Ts = new ThreadStart(runImageCollection);
                imageCollectionThread = new Thread(Ts)
                {
                    IsBackground = true
                };
                imageCollectionThread.Start();
            }

        }

        private System.Drawing.Bitmap BitmapImage2Bitmap(BitmapImage bitmapImage)
        {
            System.Drawing.Bitmap bitmap = null;
            if (bitmapImage != null)
            {
                try
                {
                    using var outStream = new MemoryStream();
                    var enc = new BmpBitmapEncoder();
                    enc.Frames.Add(BitmapFrame.Create(bitmapImage, null, null, null));
                    enc.Save(outStream);
                    bitmap = new System.Drawing.Bitmap(outStream);
                    outStream.Close();
                }
                catch (Exception ex)
                {   //do nothing.
                    //doException("bm2m: " + ex.Message);
                    logMsg(ex.Message);
                }
            }
            return bitmap;

        }

        DateTime? timeWentBlack = null;

        public bool warm()
        {
            var warmupTime = 60; //seconds, don't black out images until alive for a minute.
            return DateTime.Now.Subtract(_timeStarted).TotalSeconds > warmupTime;
        }

        //how is this used vs isExpired?
        public bool screensaverExpired()
        {
            return screensaverExpired(DateTime.Now);
        }

        internal bool screensaverExpired(DateTime now)
        {

#if (DEBUG) //minutes to run when timing out
            var minutesToRun = 1;//put back to 30
#else
            var minutesToRun = 30;
#endif
            var maxRuntimeSeconds = minutesToRun * 60;  //only run for an hour to conserve smugmugs api.

            var timeOfDay = now.Hour * 100 + now.Minute;

            var totalRuntimeSeconds = now.Subtract(manualInteruptExpiration).TotalSeconds;
            //logMsg("runtime is:" + totalRuntimeSeconds.ToString("0.00"));
            //we want to allow to run for a couple hours if manually woken up.
#if (DEBUG)
            var wakeupTime = 400;  // 8am,  (800 = 8am
            var goToBedTime = 2300;  //10PM,  2200=10pm)  

#else
            var wakeupTime = Settings.startTime;  // 8am,  (800 = 8am
            var goToBedTime = Settings.stopTime;  //10PM,  2200=10pm)  
#endif
            //debug test values, manually set these as a really dumb unit test.
            //timeOfDay = 2400;
            //totalRuntimeSeconds = 70;

            Expired = (totalRuntimeSeconds > maxRuntimeSeconds) &&
                !(timeOfDay >= wakeupTime && timeOfDay < goToBedTime);  //for testing, let it run a couple hours. then see if it wakes back up at 2p.

            return Expired;
        }


        DateTime manualInteruptExpiration = DateTime.Now;
        internal DateTime ManualInterruptExpiration
        {
            get => manualInteruptExpiration;
            set => manualInteruptExpiration = value;
        }
        //todo: delete this
        private bool defaultMute = true;
        public void toggleDefaultMute()
        {
            defaultMute = !defaultMute;
        }

        public bool isDefaultMute()
        {
            return defaultMute;
        }

        /// <summary>
        /// Toggles whether videos should be allowed to finish playing before being replaced.
        /// When enabled (true), videos will continue playing even if a new image update is triggered.
        /// When disabled (false), videos will be immediately replaced with the next image.
        /// </summary>
        public void ToggleVideoCompletion()
        {
            settings.allowVideoToFinish = !settings.allowVideoToFinish;
        }

        /// <summary>
        /// Gets the current video completion mode setting.
        /// </summary>
        public bool IsVideoCompletionEnabled()
        {
            return settings.allowVideoToFinish;
        }

        /// <summary>
        /// Sets the video completion mode directly.
        /// </summary>
        /// <param name="enabled">True to allow videos to finish, false to replace immediately</param>
        public void SetVideoCompletion(bool enabled)
        {
            settings.allowVideoToFinish = enabled;
        }

        public void resetExpiredImageCollection()
        {
            resetExpiredImageCollection(DateTime.Now);
        }

        internal void resetExpiredImageCollection(DateTime now)
        {
            if (Expired)
            {// we only want to set this if expired, to avoid always resetting the time set.
                //timeStarted = DateTime.Now;
                manualInteruptExpiration = now;
                TimeWentBlack = null;
                Expired = false;
            }
        }
        private bool expired = false;
        public ImageSet getImage()
        {
            var b = new ImageSet();
            logMsg("fetching image...");
            lock (_imageQueueLock)
            {
                if (_imageQueue.Count > 0)
                {
                    b = _imageQueue.Dequeue();
                    logMsg($"Dequeue, Image queue depth: {_imageQueue.Count}");
                }
            }

            if (screensaverExpired())
            {
                b.Bitmap = getBlackImagePixel();
            }
            else if (!b.IsVideo)
            {
                b.Bitmap = BitmapImage2Bitmap(b.BitmapImage);
            }
            b.BitmapImage = null; // release WPF image; GDI bitmap now owns the data
            return b;
        }

        /// <summary>
        /// Increments the image counter to track displayed images.
        /// Should be called after an image/video is successfully rendered/displayed.
        /// </summary>
        public void IncrementImageCounter()
        {
            try
            {
                lock (_imageCounterLock)
                {
                    _imageCounter++;
                }
                // Update tracker with latest image counter for weekly stats
                tracker?.UpdateImageCounter(_imageCounter);
            }
            catch (Exception ex)
            {
                doException($"Error incrementing image counter: {ex.Message}");
            }
        }

        /// <summary>
        /// Returns an image/video back to the queue for later display.
        /// Used when RenderSync skips rendering due to a video still playing.
        /// </summary>
        public void ReturnImageToQueue(ImageSet imageSet)
        {
            if (imageSet == null) return;
            try
            {
                lock (_imageQueueLock)
                {
                    _imageQueue.Enqueue(imageSet);
                    logMsg($"Re-enqueued image: {imageSet.Name ?? "unknown"}, Queue depth: {_imageQueue.Count}");
                }
            }
            catch (Exception ex)
            {
                doException($"Error re-enqueueing image: {ex.Message}");
            }
        }

        public System.Drawing.Bitmap getBlackImagePixel()
        {
            //just generate a black image

            if (TimeWentBlack == null)
            {
                TimeWentBlack = DateTime.Now;
            }
            var bb = new System.Drawing.Bitmap(1, 1);
            bb.SetPixel(0, 0, System.Drawing.Color.Black);
            logMsg("Setting a black pixel!");

            return bb;
        }


        private double w = 0, h = 0;
        public void setScreenDimensions(double _w, double _h)
        {
            W = _w;
            H = _h;
        }
        private System.Drawing.Bitmap cropAtRect(System.Drawing.Bitmap sourceBitmap, System.Drawing.Rectangle r)
        {
            var newBitmap = new System.Drawing.Bitmap(r.Width, r.Height);
            using (var g = System.Drawing.Graphics.FromImage(newBitmap))
            {
                g.DrawImage(sourceBitmap, -r.X, -r.Y); //todo, experiment - does it help to mamke this (sourceBitmap, 0, 0) Unclear it's even used.
            }
            return newBitmap;
        }



        private BitmapImage showImage(string URL)
        {
            return ImageLoader.DownloadImage(this, URL);
        }

        private string fetchImageUrl(ImageSizes imageSize)
        {
            return ImageLoader.GetBestImageUrl(this, imageSize);
        }

        private async Task LoadImagesAsync(Album? a, bool singleAlbumMode, int size = 2, CancellationToken cancellationToken = default)
        {
            if (a == null || a.Uris.AlbumImages == null) return;
            await ImageLoader.LoadImagesForAlbum(this, a, singleAlbumMode, size, cancellationToken).ConfigureAwait(false);
        }

        public delegate void fireExceptionDel(string msg);
        public event fireExceptionDel fireException;

        List<ImageSet> _allImages = new List<ImageSet>();

        private bool isLoadingAlbums = false; //to prevent multiple simultaneous loads.
        public bool IsLoadingAlbums()
        {
            return IsLoadingAlbums1;
        }
        private bool isConfigurationMode = false;

        public bool IsConfigurationMode
        {
            set
            {
                isConfigurationMode = value;
            }
            get
            {
                return isConfigurationMode;
            }
        }
        private void loadImagesFromAlbums()
        {
            lock (_imageDictionary)
            {
                _imageDictionary.Clear();
            }
            var cancellationToken = _cancellationTokenSource.Token;
            List<Album> albumsToLoad;
            if (Settings.load_all)
            {
                List<Album> shuffledAlbums;
                lock (_allAlbumsLock)
                {
                    lock (_randomLock)
                    {
                        shuffledAlbums = _allAlbums.OrderBy(x => _random.Next()).ToList();
                    }
                }

                // Excluded folders only apply in load-all mode.
                albumsToLoad = new List<Album>(shuffledAlbums.Count);
                foreach (var a in shuffledAlbums)
                {
                    if (Settings.excludedFolders.Any(kw =>
                        getFolder(a).IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        logMsg($"Skipping excluded folder: {getFolder(a)}");
                        continue;
                    }
                    albumsToLoad.Add(a);
                }
            }
            else
            {
                //we are loading only selected albums, based on configuration!
                albumsToLoad = new List<Album>();
                for (int i = 0; i < GalleryTable.Rows.Count; i++)
                {
                    var cat = GalleryTable.Rows[i].ItemArray[0].ToString();
                    var gal = GalleryTable.Rows[i].ItemArray[1].ToString();
                    Album a;
                    lock (_allAlbumsLock)
                    {
                        a = _allAlbums.FirstOrDefault(x => getFolder(x) == cat && x.Name == gal);
                    }
                    if (a != null)
                    {
                        albumsToLoad.Add(a);
                    }
                }
            }

            // Both modes fetch album image lists concurrently using async workers (rather than
            // Parallel.ForEach blocking ThreadPool threads on .GetResult()), bounded so we don't
            // flood the API or starve the ThreadPool, and immediately cancellable via cancellationToken.
            var sw = Stopwatch.StartNew();
            if (albumsToLoad.Count > 0)
            {
                LoadImagesFromAlbumsAsync(albumsToLoad, cancellationToken).GetAwaiter().GetResult();
            }

            logMsg($"Time to load {albumsToLoad.Count} albums: {sw.ElapsedMilliseconds} milliseconds");
        }

        private async Task LoadImagesFromAlbumsAsync(List<Album> albumsToLoad, CancellationToken cancellationToken)
        {
            var queue = new ConcurrentQueue<Album>(albumsToLoad);
            int workerCount = Math.Min(MaxConcurrentAlbumLoads, albumsToLoad.Count);
            var workers = new Task[workerCount];
            for (int i = 0; i < workerCount; i++)
            {
                workers[i] = Task.Run(async () =>
                {
                    while (queue.TryDequeue(out var album))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        try
                        {
                            if (!IsConfigurationMode)
                            {
                                await LoadImagesAsync(album, false, cancellationToken: cancellationToken).ConfigureAwait(false);
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            doException(ex.Message);
                            logMsg($"Parallel loadImages failed: {ex.Message}");
                        }
                    }
                }, cancellationToken);
            }
            await Task.WhenAll(workers).ConfigureAwait(false);
        }

        // Max albums whose image lists are fetched at once during an index load.
        // Default 8; override with the "index.threads" appSetting (same key as the Java client).
        private static readonly int MaxConcurrentAlbumLoads = ResolveIndexThreads();

        private static int ResolveIndexThreads()
        {
            return int.TryParse(fetchKey("index.threads"), out var n) && n >= 1 ? n : 8;
        }

        // Every load (startup, exhaustion-triggered, etc.) checks the on-disk cache first and
        // only hits the network if it's missing/expired/stale (fingerprint mismatch) or was
        // explicitly invalidated (manual reload, cache-failure fallback). A network load, once
        // it completes, refreshes the cache so later exhaustion reloads pick up the fresh set.
        private bool _dictionaryLoadedFromCache = false;
        private int _cacheImageDownloadFailures = 0;
        private readonly object _cacheFailureLock = new object();
        private static readonly TimeSpan CacheMaxAge = TimeSpan.FromDays(3);
        private const int MaxCacheImageFailures = 10;
        private DateTime? _cacheExpiresAtUtc = null;

        public bool DictionaryLoadedFromCache
        {
            get => _dictionaryLoadedFromCache;
            internal set => _dictionaryLoadedFromCache = value;
        }

        /// <summary>
        /// When the on-disk image dictionary cache was written/last confirmed valid, this is
        /// when it expires (createdUtc + 3 days). Null if there's no known cache (never loaded/
        /// saved this run, or it was invalidated). Shown in the stats overlay.
        /// </summary>
        public DateTime? CacheExpiresAtUtc => _cacheExpiresAtUtc;

        /// <summary>
        /// Deletes the on-disk image dictionary cache. Call this before a manual/explicit
        /// "reload the library" action so the reload goes all the way to the network, the
        /// same way it did before caching existed - even if a fresh CSMEngine instance is
        /// about to be created (which would otherwise treat its first load as a startup load
        /// and pick the cache back up).
        /// </summary>
        public void InvalidateImageDictionaryCache()
        {
            ImageDictionaryCache.Invalidate(_appName);
            _cacheExpiresAtUtc = null;
        }

        /// <summary>
        /// Called when an image sourced from the on-disk cache fails to download (e.g. a stale
        /// URL). Once too many of these accumulate, the cache is assumed bad: it's invalidated
        /// and a full network reload is triggered so the app doesn't appear stuck.
        /// </summary>
        public void RegisterCacheImageFailure()
        {
            if (!_dictionaryLoadedFromCache) return;
            int failures;
            lock (_cacheFailureLock)
            {
                failures = ++_cacheImageDownloadFailures;
            }
            if (failures > MaxCacheImageFailures)
            {
                logMsg($"Too many cache-sourced image failures ({failures}); invalidating cache and reloading.");
                _dictionaryLoadedFromCache = false;
                lock (_cacheFailureLock) { _cacheImageDownloadFailures = 0; }
                ImageDictionaryCache.Invalidate(_appName);
                _cacheExpiresAtUtc = null;
                if (!IsLoadingAlbums1)
                {
                    Task.Factory.StartNew(() => RePullAlbumsSafe());
                }
            }
        }

        // Times the most recent index build (cache hit or network load); shown on the stats page.
        private readonly Stopwatch _indexStopwatch = new Stopwatch();
        private double _lastIndexLoadSeconds = -1;

        public bool IndexLoading => _indexStopwatch.IsRunning;

        // Phase timings for the most recent network index load (0 on cache hits / before any load).
        private double _albumListSeconds, _imageFetchSeconds;
        public double AlbumListSeconds => _albumListSeconds;
        public double ImageFetchSeconds => _imageFetchSeconds;

        /// <summary>Seconds the current index build has taken, or the last completed build (-1 if none yet).</summary>
        public double IndexLoadSeconds => _indexStopwatch.IsRunning ? _indexStopwatch.Elapsed.TotalSeconds : _lastIndexLoadSeconds;

        private void loadAllImages()
        {
            if (IsLoadingAlbums1)
            {
                Debug.WriteLine($"Already loading albums!");
                return;
            }
            IsLoadingAlbums1 = true;
            _indexStopwatch.Restart();
            AllAlbums = new List<Album>();
            PlayedImages = new Dictionary<string, ImageSet>();
            var cancellationToken = _cancellationTokenSource.Token;
            try
            {
                while (Loggedin == false)
                {// I don't think I really want to do this. what if running app, we would probably want to start up config.
                    if (cancellationToken.WaitHandle.WaitOne(100)) return;
                }
                if (checkLogin(Envelope))
                {
                    var usernames = fetchUsersToLoad();

                    // Different app names depending on mode
                    if (_appName == null)
                    {
                        _appName = IsConfigurationMode ? "slideshowConfig" : "andyScreenSaver";
                    }

                    // Ensure the tracker fires regardless of whether this load ends up
                    // hitting the on-disk image dictionary cache (which returns early,
                    // below, before LoadAlbumsAsync would otherwise create it). We still want
                    // the real SmugMug account name rather than a guess, so resolve it directly
                    // (login already completed above, so this is just a lightweight user-info
                    // call, not the full album load the cache normally lets us skip).
                    if (tracker == null)
                    {
                        var trackerUsername = ResolveTrackerUsername(usernames, cancellationToken);
                        if (!string.IsNullOrEmpty(trackerUsername))
                        {
                            tracker = new Tracker(new TrackerDetails { AppName = _appName, Host = Dns.GetHostName(), Username = trackerUsername, LaunchMode = _launchMode });
                        }
                        // else: leave tracker null for now; LoadAlbumsAsync (below, or on a future
                        // run) will create it once it resolves the real name via the network.
                    }

                    if (!IsConfigurationMode)
                    {
                        var fingerprint = ImageDictionaryCache.ComputeFingerprint(Settings, GalleryTable, usernames);
                        // Streams entries directly into _imageDictionary/PlayedImages as they're
                        // parsed (rather than parsing the whole file then bulk-copying), so playback
                        // can start on the first few entries instead of waiting on the entire file.
                        if (ImageDictionaryCache.TryLoad(_appName, fingerprint, CacheMaxAge, _imageDictionary, _imageDictionary, PlayedImages, out var cachedAlbumCount, out var cachedCreatedUtc, cancellationToken))
                        {
                            _dictionaryLoadedFromCache = true;
                            _cacheExpiresAtUtc = cachedCreatedUtc + CacheMaxAge;
                            lock (_cacheFailureLock) { _cacheImageDownloadFailures = 0; }
                            lock (_allAlbumsLock)
                            {
                                _lastKnownAlbumCount = cachedAlbumCount;
                            }
                            logMsg("Loaded image dictionary from cache; skipping network album load.");
                            return;
                        }
                    }

                    _dictionaryLoadedFromCache = false;
                    // In case a corrupt/partial cache file streamed a few entries in before
                    // failing partway through - loadImagesFromAlbums() clears _imageDictionary
                    // itself, but PlayedImages needs a reset here too.
                    PlayedImages = new Dictionary<string, ImageSet>();

                    var phase = Stopwatch.StartNew();
                    foreach (var username in usernames)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (username == @"MY_NAME")
                        {
                            LoadAlbumsAsync(cancellationToken: cancellationToken).GetAwaiter().GetResult();
                        }
                        else
                        {
                            LoadAlbumsAsync(username, cancellationToken).GetAwaiter().GetResult();
                        }
                    }
                    _albumListSeconds = phase.Elapsed.TotalSeconds;
                    phase.Restart();

                    loadImagesFromAlbums();
                    _imageFetchSeconds = phase.Elapsed.TotalSeconds;

                    cancellationToken.ThrowIfCancellationRequested();
                    if (!IsConfigurationMode)
                    {
                        var fingerprint = ImageDictionaryCache.ComputeFingerprint(Settings, GalleryTable, usernames);
                        Dictionary<string, ImageSet> imagesSnapshot, playedSnapshot;
                        lock (_imageDictionary)
                        {
                            imagesSnapshot = new Dictionary<string, ImageSet>(_imageDictionary);
                        }
                        playedSnapshot = new Dictionary<string, ImageSet>(PlayedImages);
                        int albumCountSnapshot;
                        lock (_allAlbumsLock)
                        {
                            albumCountSnapshot = _allAlbums?.Count ?? 0;
                        }
                        var savedAtUtc = DateTime.UtcNow;
                        ImageDictionaryCache.Save(_appName, fingerprint, savedAtUtc, imagesSnapshot, playedSnapshot, albumCountSnapshot);
                        _cacheExpiresAtUtc = savedAtUtc + CacheMaxAge;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                logMsg("loadAllImages cancelled.");
            }
            catch (Exception ex)
            {
                doException(ex.Message);
                logMsg(ex.Message);
                //invalid login.  Stopping.
                logMsg("invalid login.  Stopping.");
            }
            finally
            {
                _indexStopwatch.Stop();
                _lastIndexLoadSeconds = _indexStopwatch.Elapsed.TotalSeconds;
                IsLoadingAlbums1 = false;
                // Save the current album count for change detection on next check.
                // Skipped when the dictionary came from the cache, since _allAlbums wasn't
                // populated from the network in that case (_lastKnownAlbumCount was already
                // restored from the cached value above).
                if (!_dictionaryLoadedFromCache)
                {
                    lock (_allAlbumsLock)
                    {
                        _lastKnownAlbumCount = _allAlbums?.Count ?? 0;
                        logMsg($"Saved album count for change detection: {_lastKnownAlbumCount}");
                    }
                }
            }

        }

        private ImageSet getRandomImage(System.Threading.CancellationToken cancellationToken = default)
        {
            return ImageSelectionHelper.TryGetRandomImage(this, cancellationToken);
        }
        public void doException(string msg)
        {
            ExceptionsRaised++;
            if (fireException != null)
            {
                fireException(msg);
            }
        }
    }

}
