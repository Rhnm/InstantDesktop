using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Threading;

namespace InstantDesktop
{
    /// <summary>
    /// Optional non-blocking logger that writes to %LocalAppData%\InstantDesktop\debug.log.
    ///
    /// Why async? Writing to disk directly inside a Windows keyboard hook can stall
    /// every keystroke on the PC. Instead, Info() only drops a string into an in-memory
    /// queue (microseconds), and a quiet background thread writes batches to disk.
    /// When disabled (the default), zero disk I/O happens.
    /// </summary>
    internal sealed class AsyncLogger : IDisposable
    {
        private const long MaxLogSizeBytes = 1024 * 1024; // Rotate at 1 MB

        private readonly ConcurrentQueue<string> _queue = new ConcurrentQueue<string>();
        private readonly AutoResetEvent _hasMessages = new AutoResetEvent(false);
        private readonly Thread _writerThread;

        private volatile bool _disposed = false;
        private volatile bool _enabled = false;

        public string LogDirectory { get; private set; }
        public string LogPath { get; private set; }

        public bool Enabled
        {
            get { return _enabled; }
            set { _enabled = value; }
        }

        public AsyncLogger(bool enabled)
        {
            LogDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                AppInfo.Name);
            LogPath = Path.Combine(LogDirectory, "debug.log");
            _enabled = enabled;

            _writerThread = new Thread(WriterLoop);
            _writerThread.IsBackground = true;
            _writerThread.Name = AppInfo.Name + "-Logger";
            _writerThread.Start();
        }

        /// <summary>
        /// Queues a timestamped message without blocking the caller.
        /// Does nothing when logging is turned off.
        /// </summary>
        public void Info(string message)
        {
            if (!_enabled || _disposed) return;

            string entry = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + message;
            _queue.Enqueue(entry);
            _hasMessages.Set();
        }

        private void WriterLoop()
        {
            StringBuilder batch = new StringBuilder(1024);

            while (true)
            {
                // Sleep until a message arrives (or wake briefly twice a second to notice shutdown).
                _hasMessages.WaitOne(500);

                batch.Length = 0;
                string line;
                while (_queue.TryDequeue(out line))
                {
                    batch.AppendLine(line);
                }

                if (batch.Length > 0)
                {
                    WriteBatchSafely(batch.ToString());
                }

                if (_disposed && _queue.IsEmpty)
                {
                    break;
                }
            }
        }

        private void WriteBatchSafely(string text)
        {
            try
            {
                Directory.CreateDirectory(LogDirectory);
                RotateLogIfTooLarge();
                File.AppendAllText(LogPath, text, new UTF8Encoding(false));
            }
            catch
            {
                // Logging errors must never interrupt keyboard handling.
            }
        }

        private void RotateLogIfTooLarge()
        {
            FileInfo file = new FileInfo(LogPath);
            if (!file.Exists || file.Length <= MaxLogSizeBytes) return;

            string backupPath = Path.Combine(LogDirectory, "debug.old.log");
            if (File.Exists(backupPath)) File.Delete(backupPath);
            File.Move(LogPath, backupPath);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _hasMessages.Set();

            try
            {
                _writerThread.Join(500);
            }
            catch { }

            _hasMessages.Dispose();
        }
    }
}
