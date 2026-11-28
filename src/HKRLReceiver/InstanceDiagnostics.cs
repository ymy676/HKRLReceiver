using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace HKRLReceiver
{
    /*
     * InstanceDiagnostics
     *
     * A per-instance, append-only diagnostic log.  It exists because the Modding API's
     * ModLog.txt and Unity's Player.log are per-user files that every game process writes;
     * two instances race on them, so a line from the failing instance can be lost.  This
     * file is named per instance (PluginConfig.DiagnosticsFileName) and every line
     * carries the PID and instance id, so two processes can never be confused.
     *
     * Append mode is deliberate: a restart must not erase the previous run's evidence.
     * Opening or writing a line never throws into the game loop; a failure is recorded in
     * Failed/LastError and passed to the caller's log delegate.
     */
    public sealed class InstanceDiagnostics : IDisposable
    {
        private readonly StreamWriter _writer;
        private readonly object _lock = new object();
        private readonly string _path;
        private readonly string _instanceId;
        private readonly int _pid;
        private readonly Action<string> _log;
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        private bool _failed;
        private string _lastError;

        public InstanceDiagnostics(string fullPath, string instanceId, Action<string> log)
        {
            _path = fullPath;
            _instanceId = instanceId ?? "";
            _pid = Process.GetCurrentProcess().Id;
            _log = log;
            try
            {
                var fs = new FileStream(_path, FileMode.Append, FileAccess.Write,
                                        FileShare.ReadWrite | FileShare.Delete);
                _writer = new StreamWriter(fs, new UTF8Encoding(false));
                _writer.AutoFlush = true;
            }
            catch (Exception e)
            {
                _failed = true;
                _lastError = e.Message;
                _log?.Invoke("diagnostics log FAILED to open '" + _path + "': " + e.Message);
            }
        }

        public string Path { get { return _path; } }
        public bool Failed { get { return _failed; } }
        public string LastError { get { return _lastError; } }

        /// <summary>Write one line.  Safe from any thread.</summary>
        public void Line(string tag, string message)
        {
            if (_writer == null)
            {
                return;
            }
            string line = "t=" + DateTime.UtcNow.ToString("O")
                          + " up=" + _clock.Elapsed.TotalSeconds.ToString("F3")
                          + " pid=" + _pid
                          + " instance=" + _instanceId
                          + " tag=" + (tag ?? "-")
                          + " " + (message ?? "");
            lock (_lock)
            {
                try
                {
                    _writer.WriteLine(line);
                }
                catch (Exception e)
                {
                    _failed = true;
                    _lastError = e.Message;
                    _log?.Invoke("diagnostics log FAILED to write '" + _path + "': "
                                 + e.Message);
                }
            }
        }

        public void Dispose()
        {
            if (_writer == null)
            {
                return;
            }
            lock (_lock)
            {
                try
                {
                    _writer.Flush();
                    _writer.Dispose();
                }
                catch (Exception)
                {
                    // Nothing useful to do while the game is shutting down.
                }
            }
        }
    }
}
