using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace HKRLReceiver.Core
{
    /// <summary>
    /// A per-instance TCP server speaking newline-delimited JSON, exactly the carrier the
    /// Python <c>SocketTransport</c> talks to.
    ///
    /// The read loop runs on a background thread; it only decodes and hands messages to the
    /// engine, which queues the game-affecting work for the main thread.  Writes are guarded
    /// by a lock because both the socket thread (the <c>received</c> ack) and the main thread
    /// (<c>accepted</c>/<c>completed</c>) send through the same connection.
    /// </summary>
    public sealed class NdjsonServer : IDisposable
    {
        private readonly ReceiverEngine _engine;
        private readonly ReceiverOptions _options;
        private readonly Action<string> _log;

        private TcpListener _listener;
        private Thread _acceptThread;
        private volatile bool _running;
        private readonly object _writeGate = new object();
        private NetworkStream _stream;
        private TcpClient _client;

        /// <summary>The port actually bound (useful when the config asked for port 0).</summary>
        public int BoundPort { get; private set; }

        public NdjsonServer(ReceiverEngine engine, ReceiverOptions options, Action<string> log = null)
        {
            _engine = engine ?? throw new ArgumentNullException(nameof(engine));
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _log = log;
        }

        public bool IsRunning => _running;

        public void Start()
        {
            if (_running) return;

            IPAddress address = IPAddress.Parse(_options.Host);
            _listener = new TcpListener(address, _options.Port);
            try
            {
                _listener.Start();
            }
            catch (Exception ex)
            {
                // Do not leave a half-initialised listener behind: the caller reports the
                // failure and a second process must be able to bind a different port cleanly.
                try { _listener.Stop(); } catch (Exception) { }
                _listener = null;
                _log?.Invoke("cannot listen on " + _options.Host + ":" + _options.Port
                             + " for instance '" + _options.InstanceId + "': " + ex.Message);
                throw;
            }
            BoundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _running = true;

            _acceptThread = new Thread(AcceptLoop)
            {
                IsBackground = true,
                Name = "HKRLReceiver.Accept",
            };
            _acceptThread.Start();

            _log?.Invoke("listening on " + _options.Host + ":" + BoundPort +
                         " for instance '" + _options.InstanceId + "'");
        }

        private void AcceptLoop()
        {
            while (_running)
            {
                TcpClient client;
                try
                {
                    client = _listener.AcceptTcpClient();
                }
                catch (SocketException)
                {
                    if (!_running) return;
                    continue;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (InvalidOperationException)
                {
                    return;
                }

                _engine.Stats.Connections++;
                try
                {
                    HandleClient(client);
                }
                catch (Exception ex)
                {
                    _log?.Invoke("client handler ended: " + ex.Message);
                }
            }
        }

        private void HandleClient(TcpClient client)
        {
            client.NoDelay = true;
            NetworkStream stream = client.GetStream();
            lock (_writeGate)
            {
                _client = client;
                _stream = stream;
            }
            _log?.Invoke("client connected to instance '" + _options.InstanceId + "'");

            try
            {
                using (var reader = new StreamReader(stream, new UTF8Encoding(false)))
                {
                    string line;
                    while (_running && (line = reader.ReadLine()) != null)
                    {
                        if (line.Trim().Length == 0) continue;

                        ProtocolMessage message;
                        try
                        {
                            message = MessageCodec.Decode(line);
                        }
                        catch (ProtocolException ex)
                        {
                            // A malformed or foreign line can never be mis-applied: it is
                            // counted and dropped rather than guessed at.
                            _engine.Stats.ProtocolErrors++;
                            _log?.Invoke("discarding malformed message: " + ex.Message);
                            continue;
                        }

                        _engine.OnInbound(message);
                    }
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            finally
            {
                lock (_writeGate)
                {
                    if (ReferenceEquals(_client, client))
                    {
                        _client = null;
                        _stream = null;
                    }
                }
                try { client.Close(); } catch (Exception) { }
                _log?.Invoke("client disconnected from instance '" + _options.InstanceId + "'");
            }
        }

        /// <summary>
        /// Thread-safe write of one message line.  Safe to call from either thread; a line
        /// with no connected client is dropped (the environment re-sends or times out).
        /// </summary>
        public void Send(string line)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(line + "\n");
            lock (_writeGate)
            {
                if (_stream == null) return;
                try
                {
                    _stream.Write(bytes, 0, bytes.Length);
                    _stream.Flush();
                }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
            }
        }

        public void Stop()
        {
            if (!_running) return;
            _running = false;

            // Closing the accepted client unblocks the socket thread's ReadLine; stopping
            // the listener alone would leave a client connection open.
            lock (_writeGate)
            {
                if (_client != null)
                {
                    try { _client.Close(); } catch (Exception) { }
                    _client = null;
                }
                _stream = null;
            }
            try { _listener?.Stop(); } catch (Exception) { }

            Thread accept = _acceptThread;
            if (accept != null)
            {
                accept.Join(2000);
                _acceptThread = null;
            }
            try { _listener = null; } catch (Exception) { }
            _log?.Invoke("receiver stopped for instance '" + _options.InstanceId + "'");
        }

        public void Dispose() => Stop();
    }
}
