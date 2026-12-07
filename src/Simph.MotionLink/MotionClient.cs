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
    /// The client's end of the daemon's TCP link: connects to it on loopback, hears
    /// the daemon's Hello and Rig, says its own Hello, sends a heartbeat every 100 ms
    /// from a thread of its own, and collects what the daemon says. Unity, the
    /// console client and the tests all use this one.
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

        // The daemon sends its Hello and Rig the moment it takes a connection on.
        private static readonly TimeSpan IntroductionWait = TimeSpan.FromSeconds(2);

        // Each of Dispose's two waits: for the last messages to go out, then for the
        // daemon to read them and close. Both take about a millisecond on loopback; the
        // limit is for a daemon that has stopped reading, and Unity waits it out on its
        // main thread as it leaves Play mode.
        private static readonly TimeSpan CloseWait = TimeSpan.FromMilliseconds(500);

        private readonly TcpClient _tcp;
        private readonly NetworkStream _stream;
        private readonly Thread _reader;
        private readonly bool? _simulatedAskedFor;
        private readonly ManualResetEventSlim _introduced = new ManualResetEventSlim(false);

        // What goes to the daemon, written by a thread of its own: a socket write can
        // block when the daemon stops reading, and the caller is Unity's main thread,
        // which must never wait on the daemon (decision 12 of 2026-12-07).
        private readonly BlockingCollection<Message> _outgoing = new BlockingCollection<Message>();

        // Null when this client never said Hello.
        private readonly Thread _writer;
        private readonly Timer _heartbeat;

        // 1 while a heartbeat waits to be written: a daemon that does not read is not
        // sent a heap of them.
        private int _heartbeatWaiting;

        // Pulsed on every status and when the connection ends, for WaitForStatus.
        private readonly object _statusArrived = new object();

        private volatile StatusReport _lastStatus;
        private volatile HelloMessage _daemon;
        private volatile RigReport _rig;
        private volatile bool _otherMachine;
        private volatile string _leaving;
        private volatile string _disconnectReason;
        private volatile bool _connected = true;

        /// <param name="program">Who this client is, for the daemon's log: "Unity", "console client"...</param>
        /// <param name="simulated">
        /// Which machine the daemon must drive: true the simulated MBC, false the
        /// platform, null either. A daemon that drives the other one is left before
        /// this client says Hello, so it never counts this client as connected and a
        /// hold it is in goes on: <see cref="Connected"/> is false and
        /// <see cref="DrivesOtherMachine"/> true.
        /// </param>
        /// <exception cref="SocketException">No daemon listens on <paramref name="port"/>.</exception>
        public MotionClient(int port = DefaultPort, string program = "client", bool? simulated = null)
        {
            _simulatedAskedFor = simulated;
            _tcp = new TcpClient { NoDelay = true };
            _tcp.Connect(IPAddress.Loopback, port);
            _stream = _tcp.GetStream();

            _reader = new Thread(ReadAll) { IsBackground = true, Name = "motion-client-read" };
            _reader.Start();

            // The daemon speaks first: its Hello says what it drives, its Rig what the
            // platform is. This client's Hello comes after both, and only to a daemon
            // it stays with; the heartbeat comes after the Hello.
            if (!_introduced.Wait(IntroductionWait))
            {
                Leave($"the daemon did not send Hello and Rig within {IntroductionWait.TotalSeconds:F0} s");
            }
            else if (_connected)
            {
                _outgoing.Add(new HelloMessage(MessageJson.Protocol, program, MessageJson.BuildOf(typeof(MotionClient))));
                _writer = new Thread(WriteAll) { IsBackground = true, Name = "motion-client-write" };
                _writer.Start();
                _heartbeat = new Timer(_ => QueueHeartbeat(), null, TimeSpan.Zero, HeartbeatEvery);
            }

            if (_writer == null) _outgoing.CompleteAdding();
        }

        /// <summary>
        /// Every message received, in order, except the statuses, which are in
        /// <see cref="LastStatus"/>: 100 of them a second would pile up here while
        /// the Editor is paused. Unity drains it once per frame with TryTake.
        /// </summary>
        public BlockingCollection<Message> Received { get; } = new BlockingCollection<Message>();

        /// <summary>The latest status report, or null before the first.</summary>
        public StatusReport LastStatus => _lastStatus;

        /// <summary>The daemon's Hello: its protocol, its build, what it drives. Null until it arrives.</summary>
        public HelloMessage Daemon => _daemon;

        /// <summary>
        /// The daemon's platform: its neutral, limits, model and calibrations, and the
        /// daemon's run. Not null once the constructor returns on a connection that lasts.
        /// </summary>
        public RigReport Rig => _rig;

        /// <summary>The daemon drives the other machine than the one asked for, and the connection was left.</summary>
        public bool DrivesOtherMachine => _otherMachine;

        /// <summary>False once the daemon has closed the connection or it broke.</summary>
        public bool Connected => _connected;

        /// <summary>Why the connection ended, for the control panel; null while it lasts.</summary>
        public string DisconnectReason => _connected ? null : _disconnectReason;

        /// <summary>Stops the heartbeat while staying connected, as a hung client would.</summary>
        public bool Silent { get; set; }

        /// <summary>
        /// Queues a message for the daemon and returns at once, whatever the daemon
        /// does; a broken connection is reported by <see cref="Connected"/>. False when
        /// the connection has ended, and nothing is sent.
        /// </summary>
        public bool Send(Message message)
        {
            if (message == null) throw new ArgumentNullException(nameof(message));
            if (!_connected) return false;

            try
            {
                _outgoing.Add(message);
                return true;
            }
            catch (InvalidOperationException)
            {
                // Closed for adding: the connection has ended.
                return false;
            }
        }

        /// <summary>The next message of type <typeparamref name="T"/>, skipping others; null on timeout.</summary>
        /// <exception cref="ArgumentException">Asked for a status, which never comes this way.</exception>
        public T WaitFor<T>(TimeSpan timeout, Func<T, bool> match = null) where T : Message
        {
            if (typeof(T) == typeof(StatusReport))
                throw new ArgumentException("statuses are not queued; wait with WaitForStatus");

            var deadline = DateTime.UtcNow + timeout;

            while (true)
            {
                var left = deadline - DateTime.UtcNow;
                if (left <= TimeSpan.Zero || !Received.TryTake(out var message, left)) return null;
                if (message is T wanted && (match == null || match(wanted))) return wanted;
            }
        }

        /// <summary>
        /// The latest status, or the first to come, that <paramref name="match"/>
        /// accepts (any, when null); null on timeout or once the connection has ended.
        /// A status that a newer one replaced before this looked is not seen.
        /// </summary>
        public StatusReport WaitForStatus(TimeSpan timeout, Func<StatusReport, bool> match = null)
        {
            var deadline = DateTime.UtcNow + timeout;

            lock (_statusArrived)
            {
                while (true)
                {
                    var status = _lastStatus;
                    if (status != null && (match == null || match(status))) return status;

                    var left = deadline - DateTime.UtcNow;
                    if (left <= TimeSpan.Zero || !_connected) return null;

                    Monitor.Wait(_statusArrived, left);
                }
            }
        }

        /// <summary>Waits until the latest status says <paramref name="state"/>.</summary>
        public StatusReport WaitForState(ServiceState state, TimeSpan timeout) =>
            WaitForStatus(timeout, s => s.State == state);

        /// <summary>On the heartbeat's timer, where an exception would end the process (Unity's, or the console client's).</summary>
        private void QueueHeartbeat()
        {
            try
            {
                if (Silent) return;
                if (Interlocked.Exchange(ref _heartbeatWaiting, 1) == 1) return;
                if (!Send(new Heartbeat())) Interlocked.Exchange(ref _heartbeatWaiting, 0);
            }
            catch (Exception)
            {
                // A heartbeat missed is what the daemon is built to notice.
            }
        }

        private void WriteAll()
        {
            try
            {
                foreach (var message in _outgoing.GetConsumingEnumerable())
                {
                    if (message is Heartbeat) Interlocked.Exchange(ref _heartbeatWaiting, 0);
                    Frames.Write(_stream, message);
                }
            }
            catch (Exception failed) when (failed is IOException || failed is ObjectDisposedException ||
                                           failed is InvalidOperationException)
            {
                // A connection that cannot be written to: the reader sees the same
                // break and reports it.
            }
            catch (Exception failed)
            {
                // Anything else ends this connection, not the process it runs in.
                Leave($"the connection's writer failed: {failed.GetType().Name}: {failed.Message}");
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

                        if (_simulatedAskedFor.HasValue && hello.Simulated != _simulatedAskedFor.Value)
                        {
                            _otherMachine = true;
                            reason = hello.Simulated
                                ? "the running daemon drives the simulated MBC, and the platform was asked for"
                                : $"the running daemon drives the platform ({hello.Machine}), and the simulated MBC was asked for";
                            break;
                        }
                    }

                    if (message is RigReport rig)
                    {
                        _rig = rig;
                        _introduced.Set();
                        continue;
                    }

                    // The daemon turns a client away with a refused Hello: one is already connected.
                    if (message is RefusedReply refused && refused.Request == MessageType.Hello)
                        reason = refused.Reason;

                    if (message is StatusReport status)
                    {
                        lock (_statusArrived)
                        {
                            _lastStatus = status;
                            Monitor.PulseAll(_statusArrived);
                        }

                        continue;
                    }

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
            catch (Exception failed)
            {
                // Anything else ends this connection, not the process it runs in.
                reason = $"the connection's reader failed: {failed.GetType().Name}: {failed.Message}";
            }

            _disconnectReason = _leaving ?? reason;
            _connected = false;
            _outgoing.CompleteAdding();
            lock (_statusArrived) Monitor.PulseAll(_statusArrived);
            _tcp.Close();
            _introduced.Set();
        }

        /// <summary>Closes the connection for <paramref name="reason"/>, which the reader then reports.</summary>
        private void Leave(string reason)
        {
            _leaving = reason;
            _tcp.Close();
        }

        /// <summary>
        /// Sends what is still queued, then closes. Waits at most
        /// <see cref="CloseWait"/> twice, for a daemon that has stopped reading;
        /// a daemon that reads takes about a millisecond.
        /// </summary>
        public void Dispose()
        {
            _heartbeat?.Dispose();
            _leaving = "closed by this client";
            _outgoing.CompleteAdding();

            // What was sent before Dispose goes out first: Unity sends Park and leaves
            // Play mode in the same frame. Closing at once lost nearly every such
            // message (measured 2026-12-08: 0 and 1 of 20 in two runs).
            _writer?.Join(CloseWait);

            // End of sending, after the data; the daemon reads to this end and closes
            // first. A socket closed with unread data in it (statuses, when Mono's GC
            // has held the reader) sends a reset instead (RFC 1122, 4.2.2.13), and a
            // reset may drop what the daemon has not read yet. Not reproduced: without
            // this step, six runs of the test lost nothing on loopback.
            try
            {
                _tcp.Client?.Shutdown(SocketShutdown.Send);
            }
            catch (Exception failed) when (failed is SocketException || failed is ObjectDisposedException)
            {
                // Already closed: nothing left to send.
            }

            _reader.Join(CloseWait);
            Leave(_leaving);
            _reader.Join(CloseWait);
            _writer?.Join(CloseWait);
        }
    }
}
