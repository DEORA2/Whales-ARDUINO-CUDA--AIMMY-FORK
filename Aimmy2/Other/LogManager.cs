using Whales2.Class;
using System.Diagnostics;
using System.IO;
using System.Windows;
using Visuality;

namespace Other
{
    internal class LogManager
    {
        public enum LogLevel
        {
            Info,
            Warning,
            Error
        }

        /// <summary>The last error logged this session and when (for bug reports), or null.</summary>
        public static LoggedError? LastError { get; private set; }

        public sealed record LoggedError(string Message, DateTime Time);

        public static void Log(LogLevel lvl, string message, bool notifyUser = false, int waitingTime = 4000)
        {
            if (lvl == LogLevel.Error) LastError = new LoggedError(message, DateTime.Now);
            if (notifyUser)
            {
                Application.Current.Dispatcher.Invoke(() =>
                {
                    new NoticeBar(message, waitingTime).Show();
                });
            }
#if DEBUG
            Debug.WriteLine(message);
#endif
            if (Dictionary.toggleState["Debug Mode"])
            {
                string logFilepath = "debug.txt";
                using StreamWriter w = new(logFilepath, true);
                string lvlPrefix = lvl.ToString().ToUpper();
                w.WriteLine($"[{DateTime.Now}] [{lvlPrefix}]: {message}");
            }
        }
    }
}
