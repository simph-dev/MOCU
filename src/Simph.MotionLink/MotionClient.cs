using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;

using Simph.Core.MotionProtocol;

namespace Simph.MotionLink
{
    /// <summary>
    /// The client's end of the daemon's TCP link: connects to it on loopback, says
    /// Hello, sends a heartbeat every 100 ms from a thread of its own, and collects
    /// what the daemon says. Unity, the console client and the tests all use this one.
    ///
    /// The heartbeat runs on its own timer, not on Unity's frame, on purpose: the
    /// daemon must keep the platform up through a slow frame or a scene load,
    /// and must notice when the process is gone. A hung main thread with a live
    /// timer is the one case it cannot tell; <see cref="Silent"/> stands in for
    /// it in the tests.
    /// </summary>
    public sealed class MotionClient : IDisposable
    {
        /// <summary>The loopback port the daemon listens on unless told otherwise.</summary>
        public const int DefaultPort = 47210;

        private static readonly TimeSpan HeartbeatEvery = TimeSpan.FromMilliseconds(100);

        private readonly TcpClient _tcp;
        private readonly NetworkStream _stream;
        private readonly object _writeLock = new object();
        private readonly Thread _reader;
        private readonly Timer _heartbeat;

        private volatile StatusReport _lastStatus;
        private volatile HelloMessage _daemon;
        private volatile string _disconnectReason;
        private volatile bool _connected = true;

        /// <param name="program">Who this client is, for the daemon's log: "Unity", "console client"...</param>
        /// <exception cref="SocketException">No daemon listens on <paramref name="port"/>.</exception>
        public MotionClient(int port = DefaultPort, string program = "client")
        {
            _tcp = new TcpClient { NoDelay = true };
            _tcp.Connect(IPAddress.Loopback, port);
            _stream = _tcp.GetStream();

            _reader = new Thread(ReadAll) { IsBackground = true, Name = "motion-client-read" };
            _reader.Start();

            // Hello before anything else, the heartbeat included.
            TrySend(new HelloMessage(MessageJson.Protocol, program, MessageJson.BuildOf(typeof(MotionClient))));
            _heartbeat = new Timer(_ => TrySend(new Heartbeat()), null, TimeSpan.Zero, HeartbeatEvery);
        }

        /// <summary>Every message received, in order. Unity drains it once per frame with TryTake.</summary>
        public BlockingCollection<Message> Received { get; } = new BlockingCollection<Message>();

        /// <summary>The last status report, or null before the first.</summary>
        public StatusReport LastStatus => _lastStatus;

        /// <summary>The daemon's Hello: its protocol and build. Null until it arrives.</summary>
        public HelloMessage Daemon => _daemon;

        /// <summary>False once the daemon has closed the connection or it broke.</summary>
        public bool Connected => _connected;

        /// <summary>Why the connection ended, for the control panel; null while it lasts.</summary>
        public string DisconnectReason => _connected ? null : _disconnectReason;

        /// <summary>Stops the heartbeat while staying connected, as a hung client would.</summary>
        public bool Silent { get; set; }

        /// <exception cref="IOException">The connection is broken.</exception>
        public void Send(Message message)
        {
            lock (_writeLock) Frames.Write(_stream, message);
        }

        /// <summary>The next message of type <typeparamref name="T"/>, skipping others; null on timeout.</summary>
        public T WaitFor<T>(TimeSpan timeout, Func<T, bool> match = null) where T : Message
        {
            var deadline = DateTime.UtcNow + timeout;

            while (true)
            {
                var left = deadline - DateTime.UtcNow;
                if (left <= TimeSpan.Zero || !Received.TryTake(out var message, left)) return null;
                if (message is T wanted && (match == null || match(wanted))) return wanted;
            }
        }

        /// <summary>Waits until a status report says <paramref name="state"/>.</summary>
        public StatusReport WaitForState(ServiceState state, TimeSpan timeout) =>
            WaitFor<StatusReport>(timeout, s => s.State == state);

        private void TrySend(Message message)
        {
            if (Silent && message is Heartbeat) return;

            try
            {
                Send(message);
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void ReadAll()
        {
            string reason = "the daemon closed the connection";

            try
            {
                var reader = new FrameReader(_stream);

                while (true)
                {
                    var message = reader.Read();
                    if (message == null) break;

                    if (message is HelloMessage hello)
                    {
                        _daemon = hello;

                        if (hello.Protocol != MessageJson.Protocol)
                        {
                            reason = $"the daemon ({hello.Build}) speaks protocol {hello.Protocol}, this client " +
                                     $"{MessageJson.Protocol}: build them from the same sources";
                            break;
                        }
                    }

                    // The daemon turns a client away with a refused Hello: one is already connected.
                    if (message is RefusedReply refused && refused.Request == MessageType.Hello)
                        reason = refused.Reason;

                    if (message is StatusReport status) _lastStatus = status;
                    Received.Add(message);
                }
            }
            catch (IOException lost)
            {
                reason = $"connection lost: {lost.Message}";
            }
            catch (ObjectDisposedException)
            {
                reason = "closed by this client";
            }
            catch (FormatException garbled)
            {
                reason = $"the daemon sent something this client cannot read: {garbled.Message}";
            }

            _disconnectReason = reason;
            _connected = false;
            _tcp.Close();
        }

        public void Dispose()
        {
            _heartbeat.Dispose();
            _tcp.Close();
            _reader.Join(TimeSpan.FromSeconds(1));
        }
    }
}
