using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Threading;

using Simph.Core.Geometry;
using Simph.Core.Time;

using Simph.Moog.Protocol;

namespace Simph.Moog.Simulation
{
    /// <summary>
    /// A stand-in for the MBC on a UDP socket: it answers every command packet
    /// with a status response in the MBC's layout (DOF feedback only), driven by
    /// a <see cref="SimulatedMbc"/>. For running the daemon, and testing its
    /// failures, with nobody near the platform.
    /// </summary>
    public sealed class FakeMbcServer : IDisposable
    {
        /// <summary>Header, fixed words, the DOF block and the word that ends the chain.</summary>
        private const int ReplySize = 68;

        private readonly Socket _socket;
        private readonly IClock _clock;
        private readonly SimulatedMbc _mbc;
        private readonly object _lock = new object();
        private readonly Thread _thread;
        private readonly byte[] _reply = new byte[ReplySize];

        private uint _packetCount;
        private volatile bool _answering = true;
        private volatile bool _stopping;

        public FakeMbcServer(IPEndPoint listenOn, IClock clock, MbcTimings? timings = null)
        {
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
            _mbc = new SimulatedMbc(timings);

            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _socket.Bind(listenOn);

            _thread = new Thread(Serve) { IsBackground = true, Name = "fake-mbc" };
            _thread.Start();
        }

        /// <summary>Where it listens; with port 0 asked for, the port the system gave.</summary>
        public IPEndPoint EndPoint => (IPEndPoint)_socket.LocalEndPoint!;

        /// <summary>False makes it take commands but send nothing back, as a lost link would.</summary>
        public bool Answering
        {
            get => _answering;
            set => _answering = value;
        }

        public MachineState State
        {
            get { lock (_lock) return _mbc.State; }
        }

        public Pose6 Pose
        {
            get { lock (_lock) return _mbc.Pose; }
        }

        /// <summary>Acts on the simulated machine between packets, such as injecting a fault.</summary>
        public void Do(Action<SimulatedMbc, Timestamp> action)
        {
            lock (_lock) action(_mbc, _clock.Now);
        }

        private void Serve()
        {
            var buffer = new byte[2048];
            EndPoint from = new IPEndPoint(IPAddress.Any, 0);

            while (!_stopping)
            {
                int length;

                try
                {
                    length = _socket.ReceiveFrom(buffer, ref from);
                }
                catch (SocketException)
                {
                    // On Windows a reply to a port nobody listens on any more
                    // comes back as a reset on the next receive; keep serving.
                    if (_stopping) return;
                    continue;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                if (!DofCommandMessage.TryRead(buffer.AsSpan(0, length), out var command, out uint statusWord, out var pose))
                    continue;

                lock (_lock)
                {
                    _mbc.Receive(command, pose, _clock.Now);
                    WriteReply(statusWord);
                }

                if (!_answering) continue;

                try
                {
                    _socket.SendTo(_reply, from);
                }
                catch (SocketException)
                {
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
            }
        }

        private void WriteReply(uint statusWord)
        {
            var r = _reply.AsSpan();
            var pose = _mbc.Pose;

            Word(r, 0, ReplySize - 16);
            Word(r, 4, ++_packetCount);
            Word(r, 8, 0);
            Word(r, 12, StatusResponse.MessageId);

            // The MBC returns the declared Status Response Word with the state in its low nibble.
            Word(r, 16, (statusWord & 0xFFFFFFF0u) | (uint)_mbc.State);
            Word(r, 20, _mbc.State == MachineState.Ready ? (uint)DiscreteIo.BaseAtHome : 0u);
            Word(r, 24, _mbc.FaultWord1);
            Word(r, 28, 0);
            Word(r, 32, 0);
            Word(r, 36, (uint)FeedbackBlock.Dof);

            Single(r, 40, pose.Roll);
            Single(r, 44, pose.Pitch);
            Single(r, 48, pose.Yaw);
            Single(r, 52, pose.Surge);
            Single(r, 56, pose.Sway);
            Single(r, 60, pose.Heave);

            Word(r, 64, 0);
        }

        private static void Word(Span<byte> reply, int offset, uint value) =>
            BinaryPrimitives.WriteUInt32BigEndian(reply.Slice(offset, 4), value);

        private static void Single(Span<byte> reply, int offset, double value) =>
            BinaryPrimitives.WriteSingleBigEndian(reply.Slice(offset, 4), (float)value);

        public void Dispose()
        {
            _stopping = true;
            _socket.Close();
            _thread.Join(TimeSpan.FromSeconds(1));
            _socket.Dispose();
        }
    }
}
