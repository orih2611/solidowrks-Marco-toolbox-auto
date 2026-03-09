// ============================================================================
// Logger.cs — Structured logging for unattended SolidWorks Toolbox export runs
// ============================================================================

using System;
using System.IO;
using System.Runtime.CompilerServices;

namespace ToolboxExporter
{
    /// <summary>
    /// Log severity levels.
    /// </summary>
    public enum LogLevel
    {
        DEBUG,
        INFO,
        WARN,
        ERROR
    }

    /// <summary>
    /// Thread-safe logger that writes to both console and a timestamped log file.
    /// </summary>
    public sealed class Logger : IDisposable
    {
        private readonly StreamWriter _writer;
        private readonly object _lock = new object();
        private readonly LogLevel _minLevel;
        private bool _disposed;

        // Running counters for summary
        public int InfoCount { get; private set; }
        public int WarnCount { get; private set; }
        public int ErrorCount { get; private set; }

        /// <summary>
        /// Creates a new Logger instance.
        /// </summary>
        /// <param name="logDirectory">Directory to write log files into.</param>
        /// <param name="minLevel">Minimum severity to log.</param>
        public Logger(string logDirectory, LogLevel minLevel = LogLevel.INFO)
        {
            _minLevel = minLevel;

            if (!Directory.Exists(logDirectory))
                Directory.CreateDirectory(logDirectory);

            string fileName = $"ToolboxExporter_{DateTime.Now:yyyyMMdd_HHmmss}.log";
            string filePath = Path.Combine(logDirectory, fileName);

            _writer = new StreamWriter(filePath, append: false) { AutoFlush = true };

            Info($"Log started — file: {filePath}");
        }

        /// <summary>
        /// Path to the current log file.
        /// </summary>
        public string LogFilePath => ((FileStream)_writer.BaseStream).Name;

        // ----- convenience methods -----

        public void Debug(string message, [CallerMemberName] string caller = "")
            => Write(LogLevel.DEBUG, message, caller);

        public void Info(string message, [CallerMemberName] string caller = "")
            => Write(LogLevel.INFO, message, caller);

        public void Warn(string message, [CallerMemberName] string caller = "")
            => Write(LogLevel.WARN, message, caller);

        public void Error(string message, Exception ex = null, [CallerMemberName] string caller = "")
        {
            string full = ex != null ? $"{message} | Exception: {ex}" : message;
            Write(LogLevel.ERROR, full, caller);
        }

        // ----- core write -----

        private void Write(LogLevel level, string message, string caller)
        {
            if (level < _minLevel) return;

            string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level,-5}] [{caller}] {message}";

            lock (_lock)
            {
                switch (level)
                {
                    case LogLevel.WARN:
                        WarnCount++;
                        Console.ForegroundColor = ConsoleColor.Yellow;
                        break;
                    case LogLevel.ERROR:
                        ErrorCount++;
                        Console.ForegroundColor = ConsoleColor.Red;
                        break;
                    default:
                        if (level == LogLevel.INFO) InfoCount++;
                        Console.ResetColor();
                        break;
                }

                Console.WriteLine(line);
                Console.ResetColor();

                _writer.WriteLine(line);
            }
        }

        // ----- summary -----

        public void WriteSummary(int totalVariants, int succeeded, int failed, int skipped)
        {
            Info("========== EXPORT SUMMARY ==========");
            Info($"Total variants enumerated : {totalVariants}");
            Info($"Succeeded                 : {succeeded}");
            Info($"Failed                    : {failed}");
            Info($"Skipped (already exists)  : {skipped}");
            Info($"Log warnings              : {WarnCount}");
            Info($"Log errors                : {ErrorCount}");
            Info("====================================");
        }

        // ----- IDisposable -----

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _writer?.Flush();
            _writer?.Dispose();
        }
    }
}
