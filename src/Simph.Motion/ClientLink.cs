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
    /// <summary>Something from another thread for the loop to act on: the client, the return preparer, a shutdown.</summary>
    public sealed class Inbound
    {
        public enum Kind { Connected, Disconnected, Request, Offer, Return, ReturnRefused, Shutdown }

        private Inbound(Kind what, Message? request = null, PreparedMovement? movement = null, string? reason = null)
        {
            What = what;
            Request = request;
            Movement = movement;
            Reason = reason;
        }

        public Kind What { get; }
        public Message? Request { get; }
        public PreparedMovement? Movement { get; }
        public string? Reason { get; }

        public static Inbound Connected() => new Inbound(Kind.Connected);
        public static Inbound Disconnected() => new Inbound(Kind.Disconnected);
        public static Inbound For(Message request) => new Inbound(Kind.Request, request: request);
        public static Inbound For(PreparedMovement movement) => new Inbound(Kind.Offer, movement: movement);
        public static Inbound ForReturn(PreparedMovement movement) => new Inbound(Kind.Return, movement: movement);
        public static Inbound ReturnNotPrepared(string reason) => new Inbound(Kind.ReturnRefused, reason: reason);
        public static Inbound Shutdown() => new Inbound(Kind.Shutdown);
    }


    /// <summary>
    /// The daemon's end of the TCP link: one client at a time, on loopback only.
    /// A second client is told why and closed; two programs steering one platform
    /// is not a state the daemon should have to resolve. Prepare is worked out
    /// here, on the connection's thread, and handed to the loop finished, so the
    /// loop sees requests in the order the client sent them.
    ///
    /// Threads: one accepts, one reads the connected client, one writes to it. A
    /// client's own trouble (a broken connection, bytes that do not parse) ends that
    /// connection; anything that breaks the listener itself goes to the daemon
    /// through <c>failed</c>.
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

        private TcpClient? _client;

        // Which connection a queued message was meant for: one queued for a client
        // that has gone is not handed to the next one.
        private volatile int _connection;
        private volatile bool _stopping;

        /// <param name="machine">What the daemon drives, for its Hello: "simulated MBC" or the platform.</param>
        public ClientListener(int port, MovementPreparer preparer, Action<Inbound> deliver, Action<string> log,
            Action<string, Exception> failed, string machine)
        {
            _hello = new HelloMessage(MessageJson.Protocol, "Simph.Motion", MessageJson.BuildOf(typeof(ClientListener)), machine);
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

        /// <summary>Queues a message for the client connected now; dropped when none is, or after Dispose.</summary>
        public void Send(Message message)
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

                    incoming.NoDelay = true;

                    // Hello goes out here, before the connection becomes the client's:
                    // the writer thread writes only to the client's, so no two threads
                    // ever write to one stream. Only this thread sets the client, so
                    // between the look and the setting it can only have gone.
                    bool busy;
                    lock (_clientLock) busy = _client != null;

                    TryWrite(incoming.GetStream(), _hello);

                    if (busy)
                    {
                        TryWrite(incoming.GetStream(), new RefusedReply(MessageType.Hello, 0,
                            "another client is connected; the daemon takes one at a time"));
                        incoming.Close();
                        _log("refused a second client");
                        continue;
                    }

                    lock (_clientLock)
                    {
                        _client = incoming;
                        _connection++;
                    }

                    _log($"client connected from {incoming.Client.RemoteEndPoint}");

                    var reader = new Thread(() => Read(incoming)) { IsBackground = true, Name = "motion-read" };
                    reader.Start();
                }
            }
            catch (Exception failed)
            {
                if (!_stopping) _failed("accepting clients", failed);
            }
        }

        private void Read(TcpClient client)
        {
            string reason = "client closed the connection";
            bool introduced = false;

            try
            {
                var reader = new FrameReader(client.GetStream());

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

            client.Close();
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
                TcpClient? client;
                lock (_clientLock) client = item.Connection == _connection ? _client : null;

                if (client == null) continue;

                try
                {
                    TryWrite(client.GetStream(), item.Message);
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
            public Outgoing(int connection, Message message)
            {
                Connection = connection;
                Message = message;
            }

            public int Connection { get; }
            public Message Message { get; }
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
        }

        public void Dispose()
        {
            _stopping = true;
            _listener.Stop();
            _outgoing.CompleteAdding();

            lock (_clientLock)
            {
                _client?.Close();
                _client = null;
            }

            _acceptor.Join(TimeSpan.FromSeconds(1));
            _writer.Join(TimeSpan.FromSeconds(1));
        }
    }
}
