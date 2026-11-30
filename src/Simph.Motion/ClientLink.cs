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
    /// here, on the connection's thread, and handed to the loop finished.
    /// </summary>
    public sealed class ClientListener : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly Action<Inbound> _deliver;
        private readonly MovementPreparer _preparer;
        private readonly Action<string> _log;
        private readonly Thread _acceptor;
        private readonly BlockingCollection<Message> _outgoing = new BlockingCollection<Message>();
        private readonly Thread _writer;
        private readonly object _clientLock = new object();

        private TcpClient? _client;
        private volatile bool _stopping;

        public ClientListener(int port, MovementPreparer preparer, Action<Inbound> deliver, Action<string> log)
        {
            _preparer = preparer ?? throw new ArgumentNullException(nameof(preparer));
            _deliver = deliver ?? throw new ArgumentNullException(nameof(deliver));
            _log = log ?? (_ => { });

            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start();

            _acceptor = new Thread(Accept) { IsBackground = true, Name = "motion-accept" };
            _acceptor.Start();

            _writer = new Thread(WriteOut) { IsBackground = true, Name = "motion-write" };
            _writer.Start();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        /// <summary>Queues a message for the client; dropped when none is connected.</summary>
        public void Send(Message message)
        {
            if (!_outgoing.IsAddingCompleted)
                _outgoing.Add(message);
        }

        private void Accept()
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

                lock (_clientLock)
                {
                    if (_client != null)
                    {
                        TryWrite(incoming.GetStream(), new RefusedReply(MessageType.Heartbeat, 0,
                            "another client is connected; the daemon takes one at a time"));
                        incoming.Close();
                        _log("refused a second client");
                        continue;
                    }

                    _client = incoming;
                }

                _log($"client connected from {incoming.Client.RemoteEndPoint}");
                _deliver(Inbound.Connected());

                var reader = new Thread(() => Read(incoming)) { IsBackground = true, Name = "motion-read" };
                reader.Start();
            }
        }

        private void Read(TcpClient client)
        {
            string reason = "client closed the connection";

            try
            {
                var stream = client.GetStream();

                while (!_stopping)
                {
                    var message = Frames.Read(stream);
                    if (message == null) break;

                    if (message is PrepareRequest prepare)
                    {
                        var movement = _preparer.Prepare(prepare, out string refusal);

                        if (movement != null)
                        {
                            _deliver(Inbound.For(movement));
                        }
                        else
                        {
                            // Still news that the client is alive.
                            _deliver(Inbound.For(new Heartbeat()));
                            Send(new RefusedReply(MessageType.Prepare, prepare.MovementId, refusal));
                            _log($"refused to prepare movement {prepare.MovementId}: {refusal}");
                        }
                    }
                    else
                    {
                        _deliver(Inbound.For(message));
                    }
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

            lock (_clientLock)
            {
                if (_client == client) _client = null;
            }

            client.Close();
            _log(reason);
            _deliver(Inbound.Disconnected());
        }

        private void WriteOut()
        {
            foreach (var message in _outgoing.GetConsumingEnumerable())
            {
                TcpClient? client;
                lock (_clientLock) client = _client;

                if (client != null)
                    TryWrite(client.GetStream(), message);
            }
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
