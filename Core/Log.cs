using System.Collections.Concurrent;

namespace HilAutomationSuite
{
    public enum LogLevel
    {
        // Protocol chatter, hidden unless "Show details" is ticked
        Debug,
        Info,
        Warning,
        Error
    }

    public record LogEntry(
        DateTime Time,
        LogLevel Level,
        string Message);

    // Thread-safe event log. Background threads only enqueue;
    // the UI drains the queue on its own timer, so no Invoke
    // is needed anywhere.
    public static class Log
    {
        private static readonly ConcurrentQueue<LogEntry> _queue = new();

        public static void Debug(string message) =>
            Write(LogLevel.Debug, message);

        public static void Info(string message) =>
            Write(LogLevel.Info, message);

        public static void Warning(string message) =>
            Write(LogLevel.Warning, message);

        public static void Error(string message) =>
            Write(LogLevel.Error, message);

        public static bool TryDequeue(out LogEntry entry) =>
            _queue.TryDequeue(out entry!);

        private static void Write(
            LogLevel level,
            string message)
        {
            _queue.Enqueue(
                new LogEntry(DateTime.Now, level, message));
        }
    }
}
