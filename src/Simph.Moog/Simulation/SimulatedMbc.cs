using System;

using Simph.Core.Geometry;
using Simph.Core.Time;

using Simph.Moog.Protocol;

namespace Simph.Moog.Simulation
{
    /// <summary>
    /// How long the simulated MBC takes over each stage. The defaults are this
    /// machine's, measured 2026-11-29 (probe logs 21-32-29 and 21-33-20).
    /// </summary>
    public sealed class MbcTimings
    {
        public MbcTimings(TimeSpan? powerUp = null, TimeSpan? rise = null, TimeSpan? park = null,
            TimeSpan? parkTail = null, TimeSpan? platformLag = null, TimeSpan? silenceTimeout = null)
        {
            PowerUp = powerUp ?? TimeSpan.FromSeconds(7.0);
            Rise = rise ?? TimeSpan.FromSeconds(5.7);
            Park = park ?? TimeSpan.FromSeconds(5.4);
            ParkTail = parkTail ?? TimeSpan.FromSeconds(1.04);
            PlatformLag = platformLag ?? TimeSpan.FromMilliseconds(100);
            SilenceTimeout = silenceTimeout ?? TimeSpan.FromMilliseconds(50);
        }

        /// <summary>In STANDBY before anything moves: the amplifiers are powered.</summary>
        public TimeSpan PowerUp { get; }

        /// <summary>From the end of power-up to neutral and ENGAGED.</summary>
        public TimeSpan Rise { get; }

        /// <summary>From Disengage to the platform at home.</summary>
        public TimeSpan Park { get; }

        /// <summary>State 0x8 with clear fault words that ends every park on this machine.</summary>
        public TimeSpan ParkTail { get; }

        /// <summary>
        /// The reported pose follows the command through a first-order lag of this
        /// time constant: a stand-in for the platform, not its model.
        /// </summary>
        public TimeSpan PlatformLag { get; }

        /// <summary>
        /// Without commands this long while engaged, it parks by itself, as the MBC
        /// does. The default is the MBC's "Host communication Timeout" of 50 packets
        /// in motionbase.xml, 50 ms at 1 kHz (read from the file, not measured). A
        /// test whose stream may stall on a busy machine sets a longer one itself.
        /// </summary>
        public TimeSpan SilenceTimeout { get; }
    }


    /// <summary>
    /// The MBC's state machine as this machine behaves, without the network:
    /// Engage is taken in READY only, Disengage in STANDBY and ENGAGED (at once,
    /// even mid-rise), a park ends with ~1 s of state 0x8, and a fault can be
    /// injected. The pose it reports is the settled position (all zero) when
    /// parked. Used by the tests of the daemon and, behind UDP, by the fake MBC.
    ///
    /// It also watches what the real MBC would only suffer: the largest step
    /// between two commands and the longest gap between two packets while it is
    /// engaged, so a test can say the stream had neither a jump nor a break.
    /// </summary>
    public sealed class SimulatedMbc
    {
        private enum Phase { Ready, PowerUp, Rise, Engaged, Park, ParkTail, Fault }

        private readonly MbcTimings _timings;

        private Phase _phase = Phase.Ready;
        private Timestamp _phaseStarted;
        private Timestamp _lastAdvance;
        private Timestamp _lastCommand;
        private bool _started;

        private Pose6 _command;
        private Pose6 _pose;
        private Pose6 _parkFrom;
        private MachineState _fault;

        // The previous packet while engaged, for the step and the gap; null when
        // the packet before was not received while engaged.
        private Pose6? _lastEngagedCommand;

        public SimulatedMbc(MbcTimings? timings = null)
        {
            _timings = timings ?? new MbcTimings();
        }

        /// <summary>The pose it reports.</summary>
        public Pose6 Pose => _pose;

        /// <summary>
        /// The largest change of the commanded pose between two packets received
        /// while engaged, per axis, as a magnitude.
        /// </summary>
        public Pose6 LargestStep { get; private set; }

        /// <summary>The longest time between two packets received while engaged.</summary>
        public TimeSpan LongestGap { get; private set; }

        /// <summary>Stays in READY whatever it is sent, as an MBC that does not take Engage would.</summary>
        public bool RefusesEngage { get; set; }

        /// <summary>Ignores Disengage: an MBC that does not park and keeps the platform up.</summary>
        public bool IgnoresDisengage { get; set; }

        /// <summary>Latched fault word 1; nonzero only in an injected fault.</summary>
        public uint FaultWord1 => _phase == Phase.Fault ? 0x1u : 0u;

        public MachineState State
        {
            get
            {
                switch (_phase)
                {
                    case Phase.Ready: return MachineState.Ready;
                    case Phase.PowerUp:
                    case Phase.Rise: return MachineState.Standby;
                    case Phase.Engaged: return MachineState.Engaged;
                    case Phase.Park: return MachineState.Parking;
                    case Phase.ParkTail: return MachineState.Fault1;
                    default: return _fault;
                }
            }
        }

        /// <summary>One command packet arriving at <paramref name="now"/>.</summary>
        public void Receive(MotionCommand command, Pose6 pose, Timestamp now)
        {
            var sinceLast = now - _lastCommand;
            Advance(now);
            Watch(pose, sinceLast);
            _lastCommand = now;
            _command = pose;

            if (command == MotionCommand.Engage && _phase == Phase.Ready && !RefusesEngage)
                Enter(Phase.PowerUp, now);
            else if (command == MotionCommand.Disengage && !IgnoresDisengage &&
                     (_phase == Phase.PowerUp || _phase == Phase.Rise || _phase == Phase.Engaged))
                BeginPark(now);
        }

        /// <summary>
        /// The step and the gap from the previous packet, if that one came while
        /// engaged: a gap that has just made it park by itself counts too.
        /// </summary>
        private void Watch(Pose6 pose, TimeSpan sinceLast)
        {
            if (_lastEngagedCommand != null)
            {
                var step = LargestStep;
                foreach (var axis in Axes.All)
                    step = step.With(axis, Math.Max(step[axis], Math.Abs(pose[axis] - _lastEngagedCommand.Value[axis])));

                LargestStep = step;
                if (sinceLast > LongestGap) LongestGap = sinceLast;
            }

            _lastEngagedCommand = _phase == Phase.Engaged ? pose : (Pose6?)null;
        }

        /// <summary>The MBC faults: it stops following commands and parks by itself.</summary>
        public void InjectFault(MachineState fault, Timestamp now)
        {
            Advance(now);
            _fault = fault;
            _parkFrom = _pose;
            Enter(Phase.Fault, now);
        }

        /// <summary>Clears an injected fault once the platform is home, as Reset would.</summary>
        public void ClearFault(Timestamp now)
        {
            Advance(now);
            if (_phase == Phase.Fault) Enter(Phase.Ready, now);
        }

        public void Advance(Timestamp now)
        {
            if (!_started)
            {
                _started = true;
                _lastAdvance = now;
                _lastCommand = now;
            }

            double dt = (now - _lastAdvance).TotalSeconds;
            _lastAdvance = now;
            var inPhase = now - _phaseStarted;

            switch (_phase)
            {
                case Phase.PowerUp:
                    if (inPhase >= _timings.PowerUp) Enter(Phase.Rise, now);
                    break;

                case Phase.Rise:
                    // Straight from settled to the pose Engage carried.
                    double risen = Math.Min(1.0, inPhase.TotalSeconds / _timings.Rise.TotalSeconds);
                    _pose = Pose6.Lerp(Pose6.Zero, _command, risen);
                    if (risen >= 1.0) Enter(Phase.Engaged, now);
                    break;

                case Phase.Engaged:
                    if (now - _lastCommand > _timings.SilenceTimeout)
                    {
                        BeginPark(now);
                        break;
                    }

                    double follow = 1.0 - Math.Exp(-dt / _timings.PlatformLag.TotalSeconds);
                    _pose = _pose + (_command - _pose) * follow;
                    break;

                case Phase.Park:
                    double parked = Math.Min(1.0, inPhase.TotalSeconds / _timings.Park.TotalSeconds);
                    _pose = Pose6.Lerp(_parkFrom, Pose6.Zero, parked);
                    if (parked >= 1.0) Enter(Phase.ParkTail, now);
                    break;

                case Phase.ParkTail:
                    if (inPhase >= _timings.ParkTail) Enter(Phase.Ready, now);
                    break;

                case Phase.Fault:
                    double down = Math.Min(1.0, inPhase.TotalSeconds / _timings.Park.TotalSeconds);
                    _pose = Pose6.Lerp(_parkFrom, Pose6.Zero, down);
                    break;
            }
        }

        private void BeginPark(Timestamp now)
        {
            _parkFrom = _pose;
            Enter(Phase.Park, now);
        }

        private void Enter(Phase phase, Timestamp now)
        {
            _phase = phase;
            _phaseStarted = now;
        }
    }
}
