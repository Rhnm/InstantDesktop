using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Threading;

namespace InstantDesktop
{
    internal sealed class AsyncLogger : IDisposable
    {
        private readonly ConcurrentQueue<string> _queue = new ConcurrentQueue<string>();
        private readonly AutoResetEvent _signal = new AutoResetEvent(false);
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
                "InstantDesktop");
            LogPath = Path.Combine(LogDirectory, "debug.log");
            _enabled = enabled;

            _writerThread = new Thread(WriterLoop);
            _writerThread.IsBackground = true;
            _writerThread.Name = "InstantDesktop-Logger";
            _writerThread.Start();
        }

        public void Info(string message)
        {
            if (!_enabled || _disposed) return;
            _queue.Enqueue(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + message);
            _signal.Set();
        }

        private void WriterLoop()
        {
            StringBuilder batch = new StringBuilder(1024);
            while (true)
            {
                _signal.WaitOne(500);
                batch.Length = 0;

                string line;
                while (_queue.TryDequeue(out line))
                {
                    batch.AppendLine(line);
                }

                if (batch.Length > 0)
                {
                    try
                    {
                        Directory.CreateDirectory(LogDirectory);
                        FileInfo fi = new FileInfo(LogPath);
                        if (fi.Exists && fi.Length > 1024 * 1024)
                        {
                            string rotated = Path.Combine(LogDirectory, "debug.old.log");
                            if (File.Exists(rotated)) File.Delete(rotated);
                            File.Move(LogPath, rotated);
                        }
                        File.AppendAllText(LogPath, batch.ToString(), new UTF8Encoding(false));
                    }
                    catch
                    {
                        // Logging must never crash the hook engine
                    }
                }

                if (_disposed && _queue.IsEmpty)
                {
                    break;
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _signal.Set();
            try
            {
                _writerThread.Join(500);
            }
            catch { }
            _signal.Dispose();
        }
    }
}
