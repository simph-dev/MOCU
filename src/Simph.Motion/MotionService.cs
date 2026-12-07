using System;
using System.Collections.Generic;

using Simph.Core.Geometry;
using Simph.Core.MotionProtocol;
using Simph.Core.Time;

using Simph.Moog.Protocol;

namespace Simph.Motion
{
    /// <summary>
    /// Decides, slot by slot, what the daemon sends to the MBC, and answers the
    /// client's requests. Everything here is a function of the requests, the
    /// MBC's replies and the clock, with no sockets and no threads, so it is
    /// tested rather than trusted. The host calls it from the 1 kHz loop only:
    /// requests first, then <see cref="Tick"/>.
    ///
    /// The rules, each from a measurement or a decision:
    /// - Engage only from READY, carrying neutral, as the MBC requires.
    /// - Park while rising: Disengage at once (obeyed in STANDBY, 2026-11-29).
    /// - Stop, Park or a lost client during a movement: it is braked to rest in
    ///   1-3 s on its own line (<see cref="MovementBrake"/>), unless finishing ends
    ///   sooner or no gentle brake fits; then it finishes. It is never cut, which
    ///   would be a jolt of its own (the developer's decisions of 2026-11-26 and
    ///   2026-12-07). After it the platform holds, or parks after Park. The host
    ///   prepares the brake off the loop when <see cref="TakeBrakeRequest"/> asks.
    /// - A started movement whose T0 has not come is cancelled instead.
    /// - Client lost: nothing new starts, and after
    ///   <see cref="ServiceTimings.LostClientHold"/> without it the platform parks.
    /// - A park from away from neutral first returns there with a movement of the
    ///   daemon's own (<see cref="ReturnToNeutral"/>), then disengages: the MBC's
    ///   own return turns the platform on the way (2026-11-30). The host prepares
    ///   the return off the loop when <see cref="TakeReturnRequest"/> asks for it.
    /// - The MBC's own state wins: a fault, or a park it did by itself, ends the
    ///   movement here too.
    /// - State 0x8 ("Fault 1") while parking is the end of every park on this
    ///   machine, not a fault (45 of 45 runs).
    /// - Which request each state takes is <see cref="RequestRules"/>; the request
    ///   methods below only carry out what it lets through.
    /// - Engage and Start need a reply from the MBC fresher than
    ///   <see cref="ServiceTimings.StaleReply"/>: nothing that starts motion goes to
    ///   a machine whose state is not known now.
    /// </summary>
    public sealed class MotionService
    {
        /// <summary>
        /// Returning is the first part of a park: the platform on its way back to
        /// neutral, reported to the client as Parking. NotParked is a park that has
        /// gone on past <see cref="ServiceTimings.ParkLimit"/>.
        /// </summary>
        private enum Stage { Starting, Ready, Engaging, Holding, Moving, Returning, Disengaging, NotParked, Fault }

        /// <summary>A pose this close to another on every axis is the same pose (1 um, 1 urad).</summary>
        private const double SamePose = 1e-6;

        private readonly Pose6 _neutral;
        private readonly TimeSpan _frame;
        private readonly ServiceTimings _timings;

        private readonly List<Message> _replies = new List<Message>();
        private readonly List<FinishedMovement> _finished = new List<FinishedMovement>();

        private Stage _stage = Stage.Starting;
        private Timestamp _stageStarted;
        private string _detail = "waiting for the MBC";
        private Pose6 _pose;
        private Timestamp _now;
        private Timestamp? _gridOrigin;
        private MachineReading _machine = MachineReading.None;

        private PreparedMovement? _prepared;

        // A prepared movement dropped as the client's connection closed. A reply then
        // would go to a connection that is gone; the next client hears of it instead.
        private DroppedReply? _droppedWhileAway;

        private PreparedMovement? _current;
        private Timestamp _currentT0;
        private bool _parkAfterCurrent;
        private bool _returnRequested;

        /// <summary>Where the brake of the client's movement under way stands.</summary>
        private enum BrakeStage { None, Asked, Braking, Finishing }

        private BrakeStage _brake;
        private bool _brakeRequested;
        private Timestamp _brakeAt;

        private readonly ClientWatch _client;

        // When the client was lost while the platform could be up: the hold before
        // the park counts from here. Null when there is nothing to count.
        private Timestamp? _parkCountdownFrom;

        // Since when the platform has been down with no client, for the daemon's
        // exit when nothing is left to do. Null while it is not.
        private Timestamp? _idleSince;

        // What the last status said, to tell a change without building a string every slot.
        private ServiceState _lastState = (ServiceState)255;
        private byte _lastMachineCode;
        private int _lastPreparedId;
        private int _lastCurrentId;
        private string _lastDetail = string.Empty;

        /// <summary>The MBC's state this slot, or null when its last reply is stale.</summary>
        private MachineState? _freshState;

        public MotionService(Pose6 neutral, TimeSpan frame, ServiceTimings? timings = null)
        {
            if (frame <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(frame));

            _neutral = neutral;
            _frame = frame;
            _timings = timings ?? new ServiceTimings();
            _client = new ClientWatch(_timings.HeartbeatTimeout);
            _pose = neutral;
        }


        /// <summary>
        /// Parked, or never seen up: nothing of the platform's is the daemon's to
        /// bring down. The daemon may exit now. Decided on the daemon's own stage,
        /// not on <see cref="ReportedState"/>, which says NoMachine whenever the MBC
        /// is silent, up or not.
        /// </summary>
        public bool IsDown => _stage == Stage.Ready || _stage == Stage.Starting;

        /// <summary>How long the platform has been down with no client, as of the last tick; zero while it is not.</summary>
        public TimeSpan IdleFor => _idleSince == null ? TimeSpan.Zero : _now - _idleSince.Value;

        /// <summary>
        /// Goes up by one whenever the state, the MBC's state, the movements or the
        /// detail of <see cref="StatusWith"/> change; poses and counts do not count.
        /// </summary>
        public int StatusVersion { get; private set; }

        /// <summary>The status as of the last tick, with what only the host knows: the loop's counts and any problem.</summary>
        public StatusReport StatusWith(LoopCounts loop, string problem) =>
            new StatusReport(ReportedState, MachineCode, _pose, _machine.ReportedPose,
                _machine.ReplyAge == TimeSpan.MaxValue ? double.PositiveInfinity : _machine.ReplyAge.TotalMilliseconds,
                _prepared?.Id ?? 0, _current?.Id ?? 0, _detail, _now, loop, problem);

        public ServiceState ReportedState
        {
            get
            {
                if (_machine.ReplyAge > _timings.NoMachineAfter) return ServiceState.NoMachine;

                switch (_stage)
                {
                    case Stage.Ready: return ServiceState.Ready;
                    case Stage.Engaging: return ServiceState.Engaging;
                    case Stage.Holding: return ServiceState.Holding;
                    case Stage.Moving: return ServiceState.Moving;
                    case Stage.Returning: return ServiceState.Parking;
                    case Stage.Disengaging: return ServiceState.Parking;
                    case Stage.NotParked: return ServiceState.NotParked;
                    case Stage.Fault: return ServiceState.Fault;
                    default: return ServiceState.NoMachine;
                }
            }
        }

        /// <summary>
        /// Moves the replies produced since the last call into <paramref name="into"/>.
        /// Called every slot, so it allocates nothing when there are none.
        /// </summary>
        public void DrainReplies(List<Message> into)
        {
            if (_replies.Count == 0) return;

            into.AddRange(_replies);
            _replies.Clear();
        }

        /// <summary>Moves the movements that ended since the last call into <paramref name="into"/>.</summary>
        public void DrainFinished(List<FinishedMovement> into)
        {
            if (_finished.Count == 0) return;

            into.AddRange(_finished);
            _finished.Clear();
        }


        // ------------------------------------------------------------ the client

        public void ClientConnected(Timestamp now)
        {
            Heard(now, "client connected");

            if (_droppedWhileAway != null)
            {
                _replies.Add(_droppedWhileAway);
                _droppedWhileAway = null;
            }
        }

        public void ClientDisconnected(Timestamp now)
        {
            if (!_client.Closed()) return;

            if (_prepared != null)
            {
                _droppedWhileAway = new DroppedReply(_prepared.Id, "the client's connection closed");
                _prepared = null;
            }

            LoseClient(now, "client disconnected");
        }

        /// <summary>A request from the client: Engage, Park, Stop, Start or Heartbeat.</summary>
        public void Handle(Message request, Timestamp now)
        {
            _now = now;
            Heard(now, "client back");

            if (request is Heartbeat) return;
            if (Refused(request.Type, MovementIdOf(request))) return;

            switch (request)
            {
                case EngageRequest _: Engage(); break;
                case ParkRequest _: Park(fromClient: true, "park requested"); break;
                case StopRequest _: Stop(); break;
                case StartRequest start: Start(start.MovementId, start.T0); break;

                default:
                    _replies.Add(new RefusedReply(request.Type, 0, $"{request.Type} is not a request the daemon takes."));
                    break;
            }
        }

        /// <summary>A movement the preparer has built and checked; it replaces any prepared before it.</summary>
        public void Offer(PreparedMovement movement, Timestamp now)
        {
            _now = now;
            Heard(now, "client back");

            if (Refused(MessageType.Prepare, movement.Id)) return;

            if (_parkAfterCurrent)
            {
                // It would be dropped by the park without a word.
                _replies.Add(new RefusedReply(MessageType.Prepare, movement.Id,
                    $"the platform parks once movement {_current!.Id} is done"));
                return;
            }

            DropPrepared($"replaced by movement {movement.Id}");
            _prepared = movement;
            _replies.Add(new PreparedReply(movement.Id, movement.Warnings));
        }

        /// <summary>Refuses, with the table's reason, a request the current state does not take.</summary>
        private bool Refused(MessageType request, int movementId)
        {
            var state = ReportedState;
            if (RequestRules.Accepts(state, request)) return false;

            _replies.Add(new RefusedReply(request, movementId, RequestRules.Refusal(state, request)));
            return true;
        }

        private static int MovementIdOf(Message request) => request is StartRequest start ? start.MovementId : 0;


        // --------------------------------------------------------------- the host

        /// <summary>A park the daemon itself decided on (a shutdown); no reply goes to the client.</summary>
        public void RequestPark(string reason, Timestamp now)
        {
            _now = now;
            Park(fromClient: false, reason);
        }

        /// <summary>
        /// Disengage now, from wherever the platform is, with no return to neutral
        /// and no brake: the host's <see cref="StepGuard"/> caught this service's
        /// output jumping, so nothing more it would send is trusted. The MBC parks
        /// the platform itself. A movement under way is reported cut short.
        /// </summary>
        public void RequestDisengage(string reason, Timestamp now)
        {
            _now = now;

            switch (_stage)
            {
                case Stage.Engaging:
                case Stage.Holding:
                case Stage.Moving:
                case Stage.Returning:
                    if (_stage == Stage.Returning) _current = null;
                    else EndCurrent(completed: false);

                    BeginDisengage(reason);
                    return;

                // Already parking, parked, or the MBC's own park after a fault.
            }
        }

        /// <summary>
        /// True once for each park that needs a return to neutral, with the pose
        /// it starts from. The host prepares it off the loop and hands it back
        /// through <see cref="OfferReturn"/> or <see cref="ReturnRefused"/>.
        /// </summary>
        public bool TakeReturnRequest(out Pose6 from)
        {
            from = _pose;
            if (!_returnRequested) return false;

            _returnRequested = false;
            return _stage == Stage.Returning;
        }

        public void OfferReturn(PreparedMovement movement, Timestamp now)
        {
            _now = now;

            // The park went another way while the return was being prepared.
            if (_stage != Stage.Returning || _current != null) return;

            if (!Same(movement.Plan.From, _pose))
            {
                BeginDisengage($"the return starts at {movement.Plan.From}, not at {_pose}; the MBC parks from where the platform is");
                return;
            }

            _current = movement;
            _currentT0 = OnGrid(now);
            _detail = $"returning to neutral over {movement.Plan.Duration.TotalSeconds:F2} s, then parking";
        }

        public void ReturnRefused(string reason, Timestamp now)
        {
            _now = now;
            if (_stage != Stage.Returning || _current != null) return;

            BeginDisengage($"no return to neutral ({reason}); the MBC parks from where the platform is");
        }

        /// <summary>
        /// True once for each brake asked for, with the movement under way and the
        /// brake point from its T0. The host prepares the brake off the loop and
        /// hands it back through <see cref="OfferBrake"/> or <see cref="BrakeRefused"/>.
        /// </summary>
        public bool TakeBrakeRequest(out PreparedMovement? movement, out TimeSpan brakeAt)
        {
            movement = null;
            brakeAt = TimeSpan.Zero;

            if (!_brakeRequested) return false;
            _brakeRequested = false;

            if (_stage != Stage.Moving || _current == null || _brake != BrakeStage.Asked) return false;

            movement = _current;
            brakeAt = _brakeAt - _currentT0;
            return true;
        }

        public void OfferBrake(PreparedMovement brake, Timestamp now)
        {
            _now = now;

            // The movement ended, or was cut short, while its brake was prepared.
            if (_brake != BrakeStage.Asked || _stage != Stage.Moving || !ReferenceEquals(brake.Stops, _current)) return;

            // Frame k of the brake equals frame k of the movement only while the
            // compensation has looked no further than the brake point, which it does
            // two frames ahead (CompensatedMotion: the filter's lead differences the
            // legs' lead, which differences the plan). From then on the two differ,
            // so the brake is taken only if this slot is at least two frames before it.
            if (now + _frame + _frame > _brakeAt)
            {
                _brake = BrakeStage.Finishing;
                _detail = $"{_detail}; the brake was ready too late, so movement {_current!.Id} finishes";
                return;
            }

            _current = brake;
            _brake = BrakeStage.Braking;
            _detail = $"{_detail}; braking movement {brake.Id} from {(_brakeAt - _currentT0).TotalSeconds:F3} s " +
                      $"to rest at {brake.Plan.Duration.TotalSeconds:F3} s";
        }

        /// <param name="movement">The movement the brake was asked for, as <see cref="TakeBrakeRequest"/> gave it.</param>
        public void BrakeRefused(PreparedMovement movement, string reason, Timestamp now)
        {
            _now = now;
            if (_brake != BrakeStage.Asked || _stage != Stage.Moving || !ReferenceEquals(movement, _current)) return;

            _brake = BrakeStage.Finishing;
            _detail = $"{_detail}; movement {_current!.Id} finishes: {reason}";
        }


        // -------------------------------------------------------------- the loop

        public SendStep Tick(Timestamp slot, MachineReading machine)
        {
            _gridOrigin ??= slot;
            _now = slot;
            _machine = machine;

            var state = machine.ReplyAge <= _timings.StaleReply ? machine.State : null;
            _freshState = state;
            var command = MotionCommand.Null;

            WatchClient(slot);

            switch (_stage)
            {
                case Stage.Starting:
                case Stage.Ready:
                    if (state == MachineState.Ready)
                    {
                        if (_stage == Stage.Starting) Enter(Stage.Ready, "parked");
                        _pose = _neutral;
                    }
                    else if (IsEngaged(state))
                    {
                        // Not engaged by us: hold where the platform is, not
                        // where we would like it, and bring it down.
                        _pose = machine.ReportedPose ?? _neutral;
                        Enter(Stage.Disengaging, "found the platform engaged; parking it");
                    }
                    else if (state == MachineState.Parking)
                    {
                        Enter(Stage.Disengaging, "the platform is parking");
                    }
                    else if (state != null && IsFault(state.Value))
                    {
                        Enter(Stage.Fault, $"the MBC is in {state}");
                    }
                    break;

                case Stage.Engaging:
                    // The time limits come first: a check after the branches below
                    // was never reached while the MBC answered READY, and Engage went
                    // out without end (Fable's M1, 2026-12-07).
                    if (state == MachineState.Ready && slot - _stageStarted > _timings.EngageTakenLimit)
                    {
                        // Nothing rose, so there is nothing to bring down.
                        Enter(Stage.Ready, $"the MBC did not take Engage in {_timings.EngageTakenLimit.TotalSeconds:F0} s " +
                                           "and stays READY; Engage is no longer sent. Check the MBC (emergency stop, inhibit)");
                    }
                    else if (slot - _stageStarted > _timings.EngageLimit)
                    {
                        BeginDisengage($"not engaged after {_timings.EngageLimit.TotalSeconds:F0} s");
                    }
                    else if (state == MachineState.Engaged)
                    {
                        _pose = _neutral;
                        Enter(Stage.Holding, "engaged at neutral");
                    }
                    else if (state == MachineState.Ready)
                    {
                        // Engage is valid only in READY; it goes out until the
                        // MBC moves on to STANDBY.
                        command = MotionCommand.Engage;
                    }
                    else if (state != null && IsFault(state.Value))
                    {
                        Enter(Stage.Fault, $"the MBC faulted while engaging: {state}");
                    }
                    else if (state == MachineState.Parking)
                    {
                        Enter(Stage.Disengaging, "the MBC parked while engaging");
                    }
                    break;

                case Stage.Holding:
                case Stage.Moving:
                    if (state != null && IsFault(state.Value))
                    {
                        EndCurrent(completed: false);
                        Enter(Stage.Fault, $"the MBC faulted: {state}");
                    }
                    else if (state == MachineState.Ready || state == MachineState.Parking)
                    {
                        EndCurrent(completed: false);
                        Enter(state == MachineState.Ready ? Stage.Ready : Stage.Disengaging, "the MBC parked by itself");
                    }
                    else if (_stage == Stage.Moving)
                    {
                        Move(slot);
                    }
                    break;

                case Stage.Returning:
                    // The return is the daemon's own movement: when it is cut
                    // short there is no client's movement to report.
                    if (state != null && IsFault(state.Value))
                    {
                        _current = null;
                        Enter(Stage.Fault, $"the MBC faulted while returning to neutral: {state}");
                    }
                    else if (state == MachineState.Ready || state == MachineState.Parking)
                    {
                        _current = null;
                        Enter(state == MachineState.Ready ? Stage.Ready : Stage.Disengaging, "the MBC parked by itself");
                    }
                    else if (_current != null)
                    {
                        Move(slot);
                    }
                    else if (slot - _stageStarted > _timings.ReturnPrepareLimit)
                    {
                        BeginDisengage("the return to neutral was not ready in time; the MBC parks from where the platform is");
                    }
                    break;

                case Stage.Disengaging:
                    if (state == MachineState.Ready)
                    {
                        _pose = _neutral;
                        Enter(Stage.Ready, "parked");
                    }
                    else if (slot - _stageStarted > _timings.ParkLimit)
                    {
                        // Not the MBC's fault state: the platform may well be up, and
                        // the park is not given up (decision 5 of 2026-12-07, Fable's S13).
                        Enter(Stage.NotParked, $"the platform did not park in {_timings.ParkLimit.TotalSeconds:F0} s; " +
                                               "check the MBC. Disengage goes on while the MBC reports itself up");
                    }
                    break;

                case Stage.NotParked:
                    if (state == MachineState.Ready)
                    {
                        _pose = _neutral;
                        Enter(Stage.Ready, "parked, late");
                    }
                    break;

                case Stage.Fault:
                    if (state == MachineState.Ready)
                    {
                        _pose = _neutral;
                        Enter(Stage.Ready, "the MBC is ready again");
                    }
                    break;
            }

            // After the switch, so the first Disengage goes out in the slot that
            // decided to park, whichever stage decided it. Valid in STANDBY and
            // ENGAGED; the pose is held, so the park adds no step of its own.
            if ((_stage == Stage.Disengaging || _stage == Stage.NotParked) && IsEngaged(state))
                command = MotionCommand.Disengage;

            if (IsDown && !_client.Present)
                _idleSince ??= slot;
            else
                _idleSince = null;

            UpdateStatusVersion();
            return new SendStep(command, _pose);
        }

        private void Move(Timestamp slot)
        {
            var movement = _current!;
            var elapsed = slot - _currentT0;

            if (elapsed < TimeSpan.Zero)
                return;

            long frameTicks = _frame.Ticks;
            int frame = (int)((elapsed.Ticks + frameTicks / 2) / frameTicks);

            if (frame < movement.Table.Count)
            {
                _pose = movement.Table[frame];
                return;
            }

            _pose = movement.End;

            if (_stage == Stage.Returning)
            {
                // The table ends on neutral to 1e-9; hold neutral itself.
                _pose = _neutral;
                _current = null;
                BeginDisengage("back at neutral; parking");
                return;
            }

            bool park = _parkAfterCurrent;
            bool stopped = movement.Stops != null;
            EndCurrent(completed: true);

            if (park)
                ParkFromHere(stopped ? $"movement {movement.Id} stopped; parking" : "parking after the movement");
            else
                Enter(Stage.Holding, stopped ? $"movement {movement.Id} stopped" : $"movement {movement.Id} done");
        }


        // -------------------------------------------------------------- requests

        private void Engage()
        {
            if (_freshState != MachineState.Ready)
            {
                _replies.Add(new RefusedReply(MessageType.Engage, 0, "Engage needs a fresh READY from the MBC"));
                return;
            }

            _pose = _neutral;
            Enter(Stage.Engaging, "engaging");
        }

        private void Park(bool fromClient, string reason)
        {
            switch (_stage)
            {
                case Stage.Engaging:
                    // Rising to neutral: nothing to return from, and no movement
                    // can be sent before ENGAGED anyway.
                    BeginDisengage(reason);
                    return;

                case Stage.Holding:
                    ParkFromHere(reason);
                    return;

                case Stage.Moving:
                    if (_now < _currentT0)
                    {
                        CancelPending();
                        ParkFromHere(reason);
                    }
                    else
                    {
                        _parkAfterCurrent = true;
                        DropPrepared($"{reason}: the platform parks");
                        _detail = $"{reason}; parking once movement {_current!.Id} has stopped";
                        AskForBrake(_now);
                    }
                    return;

                case Stage.Returning:
                case Stage.Disengaging:
                    // The table refuses the client's Park here; the daemon's own is already under way.
                    return;

                default:
                    // Ready, Starting or Fault behind a silent MBC: nothing the daemon raised.
                    if (fromClient)
                        _replies.Add(new RefusedReply(MessageType.Park, 0, "nothing to park"));
                    return;
            }
        }

        private void Stop()
        {
            switch (_stage)
            {
                case Stage.Engaging:
                    // The platform rising is motion too; stopping it means bringing it down.
                    BeginDisengage("stopped while engaging");
                    return;

                case Stage.Holding:
                    DropPrepared("stopped");
                    _detail = "stopped";
                    return;

                case Stage.Moving:
                    DropPrepared("stopped");

                    if (_now < _currentT0)
                    {
                        CancelPending();
                        Enter(Stage.Holding, "stopped before T0");
                    }
                    else if (!_parkAfterCurrent)
                    {
                        _detail = $"stopping movement {_current!.Id}";
                        AskForBrake(_now);
                    }
                    return;

                // Other stages reach here only behind a silent MBC (the table takes
                // Stop in NoMachine), and there is nothing of the client's to stop.
            }
        }

        private void Start(int movementId, Timestamp t0)
        {
            string? refusal = null;
            var onGrid = OnGrid(t0);
            var lead = onGrid - _now;

            // The table has let Start through only in Holding, but the MBC may have
            // fallen quiet for less than NoMachineAfter.
            if (_freshState == null)
                refusal = $"the MBC's last reply is {_machine.ReplyAge.TotalMilliseconds:F0} ms old";
            else if (_prepared == null || _prepared.Id != movementId)
                refusal = $"movement {movementId} is not prepared";
            else if (!Same(_prepared.Plan.From, _pose))
                refusal = $"movement {movementId} starts at {_prepared.Plan.From}, but the platform holds {_pose}";
            else if (lead < _timings.MinimumStartLead)
                refusal = $"T0 is {lead.TotalMilliseconds:F1} ms ahead; at least {_timings.MinimumStartLead.TotalMilliseconds:F0} ms is needed";
            else if (lead > _timings.MaximumStartLead)
                refusal = $"T0 is {lead.TotalSeconds:F1} s ahead; at most {_timings.MaximumStartLead.TotalSeconds:F0} s";

            if (refusal != null)
            {
                _replies.Add(new RefusedReply(MessageType.Start, movementId, refusal));
                return;
            }

            _current = _prepared;
            _prepared = null;
            _currentT0 = onGrid;
            _parkAfterCurrent = false;

            Enter(Stage.Moving, $"movement {movementId} starts at {onGrid}");
            _replies.Add(new StartedReply(movementId, onGrid));
        }


        // ------------------------------------------------------------ the client

        private void Heard(Timestamp now, string what)
        {
            if (!_client.Heard(now)) return;

            if (_parkCountdownFrom != null)
            {
                _parkCountdownFrom = null;
                _detail = what;
            }
        }

        private void WatchClient(Timestamp now)
        {
            if (_client.WentSilent(now))
                LoseClient(now, "client silent");

            if (_parkCountdownFrom != null && now - _parkCountdownFrom.Value >= _timings.LostClientHold)
            {
                _parkCountdownFrom = null;
                Park(fromClient: false, $"client lost for {_timings.LostClientHold.TotalSeconds:F0} s");
            }
        }

        private void LoseClient(Timestamp now, string what)
        {
            DropPrepared(what);

            if (_stage == Stage.Moving && now < _currentT0)
            {
                CancelPending();
                Enter(Stage.Holding, what);
            }

            if (_stage == Stage.Engaging || _stage == Stage.Holding || _stage == Stage.Moving)
            {
                _parkCountdownFrom = now;
                _detail = $"{what}; parking in {_timings.LostClientHold.TotalSeconds:F0} s unless it comes back";
            }

            // Nobody is there to see the stimulus out: it stops, and the platform holds.
            if (_stage == Stage.Moving) AskForBrake(now);
        }


        // -------------------------------------------------------------- helpers

        /// <summary>Parks from the held pose: at neutral at once, from elsewhere after the return.</summary>
        private void ParkFromHere(string reason)
        {
            if (Same(_pose, _neutral))
            {
                BeginDisengage(reason);
                return;
            }

            _parkCountdownFrom = null;
            _returnRequested = true;
            Enter(Stage.Returning, $"{reason}; returning to neutral first");
        }

        private void BeginDisengage(string reason)
        {
            _parkCountdownFrom = null;
            _returnRequested = false;
            Enter(Stage.Disengaging, reason);
        }

        /// <summary>
        /// Asks the host for a brake of the client's movement under way, from the
        /// first slot <see cref="ServiceTimings.BrakeLead"/> ahead. Once per movement.
        /// </summary>
        private void AskForBrake(Timestamp now)
        {
            if (_stage != Stage.Moving || _current == null || now < _currentT0 || _brake != BrakeStage.None) return;

            _brake = BrakeStage.Asked;
            _brakeRequested = true;
            _brakeAt = OnGrid(now + _timings.BrakeLead);
        }

        /// <summary>A movement started for a T0 that has not come: nothing of it was sent.</summary>
        private void CancelPending()
        {
            _finished.Add(new FinishedMovement(_current!, _currentT0, _now, began: false, completed: false, _pose));
            _current = null;
            _brake = BrakeStage.None;
            _brakeRequested = false;
        }

        private void EndCurrent(bool completed)
        {
            if (_current == null) return;

            bool began = _now >= _currentT0;
            bool whole = completed && began && _current.Stops == null;
            _finished.Add(new FinishedMovement(_current, _currentT0, _now, began, whole, _pose));
            _current = null;
            _parkAfterCurrent = false;
            _brake = BrakeStage.None;
            _brakeRequested = false;
        }

        /// <summary>Drops the prepared movement, if there is one, and tells the client why.</summary>
        private void DropPrepared(string reason)
        {
            if (_prepared == null) return;

            _replies.Add(new DroppedReply(_prepared.Id, reason));
            _prepared = null;
        }

        private void Enter(Stage stage, string detail)
        {
            // A prepared movement lives only while the platform holds or moves. One
            // left over from before a fault or a park would otherwise wait, and could
            // be started after the next Engage.
            if (stage != Stage.Holding && stage != Stage.Moving) DropPrepared(detail);

            _stage = stage;
            _stageStarted = _now;
            _detail = detail;
        }

        /// <summary>The first slot of the loop at or after <paramref name="t0"/>.</summary>
        private Timestamp OnGrid(Timestamp t0)
        {
            var origin = _gridOrigin ?? _now;
            long frameNs = Timestamp.ToNanoseconds(_frame);
            long since = t0.Nanoseconds - origin.Nanoseconds;
            long slots = since <= 0 ? 0 : (since + frameNs - 1) / frameNs;
            return new Timestamp(origin.Nanoseconds + slots * frameNs);
        }

        private byte MachineCode =>
            _machine.State.HasValue ? (byte)_machine.State.Value : StatusReport.NoMachineState;

        private void UpdateStatusVersion()
        {
            var state = ReportedState;
            byte machineCode = MachineCode;
            int preparedId = _prepared?.Id ?? 0;
            int currentId = _current?.Id ?? 0;

            if (state == _lastState && machineCode == _lastMachineCode && preparedId == _lastPreparedId &&
                currentId == _lastCurrentId && string.Equals(_detail, _lastDetail, StringComparison.Ordinal))
                return;

            _lastState = state;
            _lastMachineCode = machineCode;
            _lastPreparedId = preparedId;
            _lastCurrentId = currentId;
            _lastDetail = _detail;
            StatusVersion++;
        }

        private static bool IsEngaged(MachineState? state) =>
            state == MachineState.Engaged || state == MachineState.Standby || state == MachineState.Frozen;

        private static bool IsFault(MachineState state) =>
            state == MachineState.Fault1 || state == MachineState.Fault2 || state == MachineState.Fault2Hold ||
            state == MachineState.Disabled || state == MachineState.Inhibited;

        private static bool Same(Pose6 a, Pose6 b)
        {
            foreach (var axis in Axes.All)
            {
                if (Math.Abs(a[axis] - b[axis]) > SamePose) return false;
            }

            return true;
        }
    }
}
