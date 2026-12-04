using System.Diagnostics;
using System.Threading;

namespace andyScreenSaver
{
  
    internal class ApplicationMutexSingleton
    {
#if (DEBUG)  //allow a debug mutex to run at same time as release version
        string mutexName = "AndysScreensaverApplication-Debug";
#else
        string mutexName = "AndysScreensaverApplication";
#endif
        private Mutex mutex = null;
        bool alreadyRunning = false;

        private static ApplicationMutexSingleton instance;
        private ApplicationMutexSingleton()
        {
            mutex = new Mutex(true, mutexName, out bool createdNew);
            {
                if (createdNew)
                {
                    alreadyRunning = false;
                    Debug.WriteLine("this is the new instance!");
                }
                else
                {
                    Debug.WriteLine("Another instance of the application is already running.");

                    alreadyRunning = true;
                }
            }
        }

        public bool AlreadyRunning
        {
            get
            {
                return alreadyRunning;
            }
        }

        public void Release()
        {
            var m = Interlocked.Exchange(ref mutex, null);
            if (m == null) return;
            try
            {
                if (!alreadyRunning)
                {
                    m.ReleaseMutex();
                }
            }
            catch { }
            try
            {
                m.Dispose();
            }
            catch { }
        }

        ~ApplicationMutexSingleton()
        {
            mutex = null;
        }

        public static ApplicationMutexSingleton Instance
        {
            get
            {
                // If the instance is null, create a new instance
                if (instance == null)
                {
                    instance = new ApplicationMutexSingleton();
                }
                return instance;
            }
        }
    }
}
