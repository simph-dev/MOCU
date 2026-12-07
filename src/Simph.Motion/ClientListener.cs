using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;

using Simph.Core.MotionProtocol;
using Simph.MotionLink;

namespace Simph.Motion
{
    /// <summary>
    /// The daemon's end of the TCP link: one client at a time, on loopback only.
    /// A second client is told why and closed; two programs steering one platform
    /// is not a state the daemon should have to resolve. Prepare is worked out
    /// here, on the connection's thread, and handed to the loop finished, so the
    /// loop sees requests in the order the client sent them.
    ///
    /// Threads: one accepts, one reads the connected client, one writes to it. A
    /// client's own trouble (a broken connection, bytes that do not parse, an error
    /// while one incoming connection is set up) ends that connection only; the
    /// daemon goes on and waits for the client as for any lost one. Only what
    /// breaks the listener itself goes to the daemon through <c>failed</c>.
    /// </summary>
    public sealed class ClientListener : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly Action<Inbound> _deliver;
        private readonly MovementPreparer _preparer;
        private readonly Action<string> _log;
        private readonly Action<string, Exception> _failed;
        private readonly Thread _acceptor;
        private readonly BlockingCollection<Outgoing> _outgoing = new BlockingCollection<Outgoing>();
        private readonly Thread _writer;
        private readonly object _clientLock = new object();
        private readonly HelloMessage _hello;
        private readonly RigReport _rig;

        private readonly object _statusLock = new object();

        private ClientConnection? _client;

        // The latest status not yet written, or null. While one waits, a newer one
        // takes its place instead of queueing behind it: a client that connects and
        // never reads costs the daemon one status, not 100 more every second.
        private StatusReport? _waitingStatus;

        // Which connection a queued message was meant for: one queued for a client
        // that has gone is not handed to the next one.
        private volatile int _connection;
        private volatile bool _stopping;

        /// <param name="machine">What the daemon drives, for its Hello: "simulated MBC" or the platform.</param>
        /// <param name="simulated">For its Hello: the daemon drives the simulated MBC.</param>
        /// <param name="rig">Sent to each client after the Hello.</param>
        public ClientListener(int port, MovementPreparer preparer, Action<Inbound> deliver, Action<string> log,
            Action<string, Exception> failed, string machine, bool simulated, RigReport rig)
        {
            _hello = new HelloMessage(MessageJson.Protocol, "Simph.Motion", MessageJson.BuildOf(typeof(ClientListener)),
                machine, simulated);
            _rig = rig ?? throw new ArgumentNullException(nameof(rig));
            _preparer = preparer ?? throw new ArgumentNullException(nameof(preparer));
            _deliver = deliver ?? throw new ArgumentNullException(nameof(deliver));
            _log = log ?? (_ => { });
            _failed = failed ?? throw new ArgumentNullException(nameof(failed));

            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start();

            _acceptor = new Thread(Accept) { IsBackground = true, Name = "motion-accept" };
            _acceptor.Start();

            _writer = new Thread(WriteOut) { IsBackground = true, Name = "motion-write" };
            _writer.Start();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        /// <summary>
        /// Queues a message for the client connected now; dropped when none is, or
        /// after Dispose. A status is kept as the latest only: one sent while the
        /// previous still waits replaces it in its place in the queue.
        /// </summary>
        public void Send(Message message)
        {
            if (message is StatusReport status)
            {
                bool oneWaits;
                lock (_statusLock)
                {
                    oneWaits = _waitingStatus != null;
                    _waitingStatus = status;
                }

                // An empty item stands for "the latest status", taken as it is written.
                if (!oneWaits) Enqueue(null);
                return;
            }

            Enqueue(message);
        }

        private void Enqueue(Message? message)
        {
            try
            {
                _outgoing.Add(new Outgoing(_connection, message));
            }
            catch (InvalidOperationException)
            {
                // Disposed: the daemon is shutting down.
            }
        }

        private StatusReport? TakeWaitingStatus()
        {
            lock (_statusLock)
            {
                var status = _waitingStatus;
                _waitingStatus = null;
                return status;
            }
        }

        private void Accept()
        {
            try
            {
                while (!_stopping)
                {
                    TcpClient incoming;

                    try
                    {
                        incoming = _listener.AcceptTcpClient();
                    }
                    catch (SocketException)
                    {
                        return;
                    }
                    catch (ObjectDisposedException)
                    {
                        return;
                    }

                    try
                    {
                        TakeOn(incoming);
                    }
                    catch (Exception failed)
                    {
                        // One connection that could not be set up (it died during
                        // the handshake, say) is that connection's trouble, not the
                        // listener's: close it and go on accepting.
                        lock (_clientLock)
                        {
                            if (_client?.Client == incoming) _client = null;
                        }

                        Close(incoming);
                        _log($"an incoming connection could not be taken on and was closed: {failed.GetType().Name}: {failed.Message}");
                    }
                }
            }
            catch (Exception failed)
            {
                if (!_stopping) _failed("accepting clients", failed);
            }
        }

        private void TakeOn(TcpClient incoming)
        {
            incoming.NoDelay = true;

            // The stream is taken once, here: a TcpClient asked for its stream after
            // the peer has reset it throws, and that must never happen in the writer.
            var connection = new ClientConnection(incoming, incoming.GetStream());

            // Hello and Rig go out here, before the connection becomes the client's:
            // the writer thread writes only to the client's, so no two threads ever
            // write to one stream. Only this thread sets the client, so between the
            // look and the setting it can only have gone.
            bool busy;
            lock (_clientLock) busy = _client != null;

            TryWrite(connection.Stream, _hello);

            if (busy)
            {
                TryWrite(connection.Stream, new RefusedReply(MessageType.Hello, 0,
                    "another client is connected; the daemon takes one at a time"));
                Close(incoming);
                _log("refused a second client");
                return;
            }

            TryWrite(connection.Stream, _rig);

            string from = incoming.Client.RemoteEndPoint?.ToString() ?? "an unknown address";

            lock (_clientLock)
            {
                _client = connection;
                _connection++;
            }

            _log($"client connected from {from}");

            var reader = new Thread(() => Read(connection)) { IsBackground = true, Name = "motion-read" };
            reader.Start();
        }

        private void Read(ClientConnection client)
        {
            string reason = "client closed the connection";
            bool introduced = false;

            try
            {
                var reader = new FrameReader(client.Stream);

                while (!_stopping)
                {
                    var message = reader.Read();
                    if (message == null) break;

                    if (!introduced)
                    {
                        // The loop hears of a client only once it has said who it is
                        // and speaks this protocol; a wrong one never cancels a hold.
                        if (!(message is HelloMessage hello))
                        {
                            reason = $"client began with {message.Type}, not Hello; closed";
                            break;
                        }

                        if (hello.Protocol != MessageJson.Protocol)
                        {
                            reason = $"client {hello.Program} ({hello.Build}) speaks protocol {hello.Protocol}, " +
                                     $"the daemon {MessageJson.Protocol}; closed";
                            break;
                        }

                        introduced = true;
                        _log($"client is {hello.Program} ({hello.Build})");
                        _deliver(Inbound.Connected());
                        continue;
                    }

                    if (message is PrepareRequest prepare)
                        Prepare(prepare);
                    else if (message is HelloMessage)
                        _deliver(Inbound.For(new Heartbeat()));
                    else
                        _deliver(Inbound.For(message));
                }
            }
            catch (FormatException garbled)
            {
                reason = $"client sent something unreadable: {garbled.Message}";
            }
            catch (IOException lost)
            {
                reason = $"connection lost: {lost.Message}";
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception failed)
            {
                // A fault of this connection's handling, not of the platform: the
                // connection ends, the loop counts the client lost, and the client
                // may connect again.
                reason = $"connection dropped after an unexpected error: {failed}";
            }

            // Disconnected goes to the loop before the slot is free, so it always
            // comes before the next client's Connected.
            _log(reason);
            if (introduced) _deliver(Inbound.Disconnected());

            lock (_clientLock)
            {
                if (_client == client) _client = null;
            }

            Close(client.Client);
        }

        private void Prepare(PrepareRequest prepare)
        {
            PreparedMovement? movement;
            string refusal;

            try
            {
                movement = _preparer.Prepare(prepare, out refusal);
            }
            catch (Exception failed)
            {
                // The preparer catches what a bad plan throws; anything else is a
                // fault in it. That movement is refused; the daemon carries on.
                movement = null;
                refusal = $"could not be prepared: {failed.GetType().Name}: {failed.Message}";
                _log($"preparing movement {prepare.MovementId} failed: {failed}");
            }

            if (movement != null)
            {
                _deliver(Inbound.For(movement));
                return;
            }

            // Still news that the client is alive.
            _deliver(Inbound.For(new Heartbeat()));
            Send(new RefusedReply(MessageType.Prepare, prepare.MovementId, refusal));
            _log($"refused to prepare movement {prepare.MovementId}: {refusal}");
        }

        private void WriteOut()
        {
            foreach (var item in _outgoing.GetConsumingEnumerable())
            {
                // The waiting status is taken even when it is not written, so that the
                // next one queues its place again.
                var message = item.Message ?? TakeWaitingStatus();

                ClientConnection? client;
                lock (_clientLock) client = item.Connection == _connection ? _client : null;

                if (client == null || message == null) continue;

                try
                {
                    TryWrite(client.Stream, message);
                }
                catch (Exception failed)
                {
                    // Not a broken connection (TryWrite takes those): a message that
                    // cannot be written is a fault in the daemon.
                    _failed("writing to the client", failed);
                }
            }
        }

        private readonly struct Outgoing
        {
            public Outgoing(int connection, Message? message)
            {
                Connection = connection;
                Message = message;
            }

            public int Connection { get; }

            /// <summary>Null for the waiting status.</summary>
            public Message? Message { get; }
        }

        private static void TryWrite(Stream stream, Message message)
        {
            try
            {
                Frames.Write(stream, message);
            }
            catch (IOException)
            {
                // The reader sees the same break and reports the client lost.
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
                // A socket the peer has reset says it is not connected; also the
                // reader's to report.
            }
        }

        private static void Close(TcpClient client)
        {
            try
            {
                client.Close();
            }
            catch (Exception)
            {
                // Closing is the last thing done with it; nothing to do if it fails.
            }
        }

        public void Dispose()
        {
            _stopping = true;
            _listener.Stop();
            _outgoing.CompleteAdding();

            lock (_clientLock)
            {
                if (_client != null) Close(_client.Client);
                _client = null;
            }

            _acceptor.Join(TimeSpan.FromSeconds(1));
            _writer.Join(TimeSpan.FromSeconds(1));
        }

        /// <summary>A connected client and its stream, taken once when the connection was accepted.</summary>
        private sealed class ClientConnection
        {
            public ClientConnection(TcpClient client, NetworkStream stream)
            {
                Client = client;
                Stream = stream;
            }

            public TcpClient Client { get; }
            public NetworkStream Stream { get; }
        }
    }
}
