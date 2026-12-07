using System;
using System.Collections.Generic;
using System.Linq;

using Simph.Core.Geometry;
using Simph.Core.MotionProtocol;
using Simph.Core.Time;
using Simph.Moog.Protocol;
using Simph.Moog.Simulation;
using Simph.Motion;

namespace Simph.Core.Tests;

/// <summary>
/// The daemon's decisions, run millisecond by millisecond against a simulated
/// MBC that behaves as this one was measured to (engage 12.7 s, Disengage obeyed
/// mid-rise, every park ending in ~1 s of state 0x8). No sockets, no threads.
/// </summary>
public class MotionServiceTests
{
    private static readonly TimeSpan Frame = TimeSpan.FromMilliseconds(1);

    /// <summary>
    /// The largest step between two commands any test may send while the MBC is
    /// engaged: what the validator allows a command table, two frames of each
    /// axis's top speed (1 mm on surge and sway).
    /// </summary>
    private static readonly Pose6 AllowedStep = AllowedSteps();

    private static Pose6 AllowedSteps()
    {
        var step = Pose6.Zero;
        foreach (var axis in Axes.All)
            step = step.With(axis, 2.0 * LabSetup.Envelope[axis].MaxSpeed * Frame.TotalSeconds);
        return step;
    }

    /// <summary>
    /// The service, the simulated MBC and a client that sends heartbeats, in lockstep.
    /// After every slot it checks that the command has not jumped while the MBC is
    /// engaged, so every test here is also a test of that.
    /// </summary>
    private sealed class Rig
    {
        public readonly MotionService Service = new MotionService(LabSetup.Neutral, Frame);
        public readonly SimulatedMbc Mbc;
        public readonly MovementPreparer Preparer = new MovementPreparer(LabSetup.Model, LabSetup.Envelope);
        public readonly List<Message> Replies = new List<Message>();
        public readonly List<FinishedMovement> Finished = new List<FinishedMovement>();
        public readonly List<(Timestamp at, SendStep step)> Sent = new List<(Timestamp, SendStep)>();
        public readonly HashSet<ServiceState> StatesSeen = new HashSet<ServiceState>();

        public readonly ReturnToNeutral Return;

        public Timestamp Now = new Timestamp(5_000_000_000);
        public bool ClientSendsHeartbeats = true;
        public bool MbcAnswers = true;

        /// <summary>False: the host never answers a request for a return, as if its preparation hung.</summary>
        public bool PreparesReturns = true;
        public int ReturnsRequested;
        public PreparedMovement? LastReturn;

        public readonly MovementBrake Brake;

        /// <summary>Between the service and the MBC, as in the daemon.</summary>
        public readonly StepGuard Guard = new StepGuard(AllowedStep);

        /// <summary>
        /// Changes what the service sends before the guard sees it: a fault in the
        /// service, made on purpose. Without it the guard must never trip.
        /// </summary>
        public Func<Timestamp, SendStep, SendStep>? Corrupt;
        public string? GuardTripped;

        /// <summary>How long the host takes to prepare a brake: it is offered in the first slot this long after the request.</summary>
        public TimeSpan BrakeTakes = TimeSpan.FromMilliseconds(50);
        public int BrakesRequested;
        public PreparedMovement? LastBrake;
        public string LastBrakeRefusal = "";

        private Timestamp _lastHeartbeat;
        private Timestamp _lastReply;
        private MachineState? _replyState;
        private Pose6? _replyPose;
        private PreparedMovement? _return;
        private PreparedMovement? _brake;
        private Timestamp _brakeReadyAt;

        /// <summary>False lets a test look at a step itself: see <see cref="A_platform_found_engaged_is_parked_from_where_it_is"/>.</summary>
        public bool ChecksSteps = true;

        public Rig(SimulatedMbc? mbc = null, bool checksSteps = true, Timestamp? start = null)
        {
            ChecksSteps = checksSteps;
            if (start != null) Now = start.Value;
            Mbc = mbc ?? new SimulatedMbc();
            Return = new ReturnToNeutral(LabSetup.Neutral, Preparer);
            Brake = new MovementBrake(Preparer);
            Service.ClientConnected(Now);
            _lastHeartbeat = Now;

            // The service knows nothing until the MBC's first reply.
            Step();
            Step();
        }

        public void Request(Message request)
        {
            Service.Handle(request, Now);
            Service.DrainReplies(Replies);
        }

        public void Offer(PreparedMovement movement)
        {
            Service.Offer(movement, Now);
            Service.DrainReplies(Replies);
        }

        public void Step()
        {
            if (ClientSendsHeartbeats && Now - _lastHeartbeat >= TimeSpan.FromMilliseconds(100))
            {
                Service.Handle(new Heartbeat(), Now);
                _lastHeartbeat = Now;
            }

            // As in the daemon: a return prepared off the loop arrives before a later slot's tick.
            if (_return != null)
            {
                Service.OfferReturn(_return, Now);
                _return = null;
            }

            if (_brake != null && Now >= _brakeReadyAt)
            {
                Service.OfferBrake(_brake, Now);
                _brake = null;
            }

            var age = _replyState == null ? TimeSpan.MaxValue : Now - _lastReply;
            var step = Service.Tick(Now, new MachineReading(_replyState, _replyPose, age));
            if (Corrupt != null) step = Corrupt(Now, step);

            step = Guard.Pass(step, _replyState, out string? jump);
            if (jump != null)
            {
                if (Corrupt == null) Assert.Fail($"at {Now} the step guard caught the service: {jump}");
                GuardTripped ??= jump;
                Service.RequestDisengage(jump, Now);
            }

            Sent.Add((Now, step));
            StatesSeen.Add(Service.ReportedState);

            if (Service.TakeReturnRequest(out var from))
            {
                ReturnsRequested++;

                if (PreparesReturns)
                {
                    _return = Return.Prepare(from, out string reason);
                    LastReturn = _return;
                    if (_return == null) Service.ReturnRefused(reason, Now);
                }
            }

            if (Service.TakeBrakeRequest(out var movement, out var brakeAt))
            {
                BrakesRequested++;
                _brake = Brake.Prepare(movement!, brakeAt, out string reason);
                _brakeReadyAt = Now + BrakeTakes;
                LastBrake = _brake;
                LastBrakeRefusal = reason;
                if (_brake == null) Service.BrakeRefused(movement!, reason, Now);
            }

            Mbc.Receive(step.Command, step.Pose, Now);
            if (ChecksSteps) AssertNoJump();

            if (MbcAnswers)
            {
                _replyState = Mbc.State;
                _replyPose = Mbc.Pose;
                _lastReply = Now;
            }

            Service.DrainReplies(Replies);
            Service.DrainFinished(Finished);
            Now += Frame;
        }

        public void Run(TimeSpan duration)
        {
            var end = Now + duration;
            while (Now < end) Step();
        }

        private void AssertNoJump()
        {
            var largest = Mbc.LargestStep;

            foreach (var axis in Axes.All)
            {
                if (largest[axis] > AllowedStep[axis])
                    Assert.Fail($"by {Now} the command stepped {largest[axis]:G4} on {axis} in one frame while the MBC was " +
                                $"engaged, more than the {AllowedStep[axis]:G4} allowed");
            }
        }

        /// <summary>Steps until the service reports <paramref name="state"/>; fails past <paramref name="limit"/>.</summary>
        public TimeSpan RunUntil(ServiceState state, TimeSpan limit)
        {
            var start = Now;

            while (Service.ReportedState != state)
            {
                Assert.True(Now - start < limit, $"still {Service.ReportedState} after {limit}; wanted {state}");
                Step();
            }

            return Now - start;
        }

        public void Engage()
        {
            Request(new EngageRequest());
            RunUntil(ServiceState.Holding, TimeSpan.FromSeconds(20));
        }

        public PreparedMovement Prepare(int id, double headingDegrees = 16.0, Pose6? from = null)
        {
            var plan = LabSetup.Intended(headingDegrees);
            if (from != null) plan = new Simph.Core.Motion.MotionPlan(from.Value, from.Value + (plan.To - plan.From),
                plan.Duration, plan.T0, plan.Profile);

            return Prepare(id, plan);
        }

        public PreparedMovement Prepare(int id, Simph.Core.Motion.MotionPlan plan)
        {
            var movement = Preparer.Prepare(PrepareRequest.For(id, plan), out string reason);
            Assert.True(movement != null, reason);

            Offer(movement!);
            return movement!;
        }

        /// <summary>Starts a prepared movement with T0 that far ahead; returns the T0 the service confirmed.</summary>
        public Timestamp Start(int id, TimeSpan lead)
        {
            Request(new StartRequest(id, Now + lead));
            Step();
            return Assert.IsType<StartedReply>(Replies.Last()).T0;
        }

        public T Last<T>() where T : Message => Replies.OfType<T>().Last();
    }


    // ---------------------------------------------------------------- engaging

    [Fact]
    public void Engage_rises_to_neutral_and_holds_it()
    {
        var rig = new Rig();
        Assert.Equal(ServiceState.Ready, rig.Service.ReportedState);

        rig.Request(new EngageRequest());
        var took = rig.RunUntil(ServiceState.Holding, TimeSpan.FromSeconds(20));

        Assert.InRange(took.TotalSeconds, 12.6, 12.8);
        Assert.Equal(MachineState.Engaged, rig.Mbc.State);
        Assert.Equal(LabSetup.Neutral, rig.Sent.Last().step.Pose);
    }

    [Fact]
    public void Engage_is_refused_unless_parked()
    {
        var rig = new Rig();
        rig.Request(new EngageRequest());
        rig.Run(TimeSpan.FromSeconds(1));

        rig.Request(new EngageRequest());

        Assert.Equal(MessageType.Engage, rig.Last<RefusedReply>().Request);
    }

    /// <summary>Measured on the platform 2026-11-29: Disengage in STANDBY is obeyed on the next reply.</summary>
    [Theory]
    [InlineData(3.0)]
    [InlineData(10.0)]
    public void Park_while_rising_brings_it_down_at_once(double secondsIntoEngage)
    {
        var rig = new Rig();
        rig.Request(new EngageRequest());
        rig.Run(TimeSpan.FromSeconds(secondsIntoEngage));

        rig.Request(new ParkRequest());
        rig.Run(TimeSpan.FromMilliseconds(2));

        Assert.Equal(MachineState.Parking, rig.Mbc.State);
        rig.RunUntil(ServiceState.Ready, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void Stop_while_rising_parks_too()
    {
        var rig = new Rig();
        rig.Request(new EngageRequest());
        rig.Run(TimeSpan.FromSeconds(9));

        rig.Request(new StopRequest());
        rig.RunUntil(ServiceState.Ready, TimeSpan.FromSeconds(10));
    }

    /// <summary>
    /// Fable's M1: while the MBC answered READY, Engage went out every slot without
    /// end, and the platform would have risen whenever the cause cleared. Now it goes
    /// out for a second at most (the MBC took it within 3-7 ms in all 9 logged engages).
    /// </summary>
    [Fact]
    public void Engage_goes_out_for_a_second_at_most_while_the_MBC_stays_READY()
    {
        var rig = new Rig(new SimulatedMbc { RefusesEngage = true });
        var asked = rig.Now;

        rig.Request(new EngageRequest());
        rig.Run(TimeSpan.FromSeconds(5));

        var engages = rig.Sent.Where(s => s.step.Command == MotionCommand.Engage).ToList();
        Assert.NotEmpty(engages);
        Assert.True(engages.Last().at - asked <= TimeSpan.FromSeconds(1) + Frame, $"Engage still sent at {engages.Last().at - asked}");

        Assert.Equal(ServiceState.Ready, rig.Service.ReportedState);
        Assert.Contains("did not take Engage", rig.Service.StatusWith(default, "").Detail);

        // Nothing is left armed: the MBC taking Engage later finds nothing to take.
        rig.Mbc.RefusesEngage = false;
        rig.Run(TimeSpan.FromSeconds(1));
        Assert.Equal(MachineState.Ready, rig.Mbc.State);
    }

    /// <summary>An MBC that takes Engage but never gets the platform up is brought down after 30 s.</summary>
    [Fact]
    public void A_platform_not_engaged_in_30_s_is_brought_down()
    {
        var rig = new Rig(new SimulatedMbc(new MbcTimings(powerUp: TimeSpan.FromSeconds(100))));

        rig.Request(new EngageRequest());
        var took = rig.RunUntil(ServiceState.Parking, TimeSpan.FromSeconds(31));

        Assert.InRange(took.TotalSeconds, 30.0, 30.01);
        Assert.Contains("not engaged after 30 s", rig.Service.StatusWith(default, "").Detail);
        rig.Step();
        Assert.Equal(MachineState.Parking, rig.Mbc.State);
        rig.RunUntil(ServiceState.Ready, TimeSpan.FromSeconds(10));
    }

    /// <summary>State 0x8 ends every park here (45 of 45 runs); the panel must not show it as a fault.</summary>
    [Fact]
    public void The_end_of_a_park_is_not_reported_as_a_fault()
    {
        var rig = new Rig();
        rig.Engage();

        rig.Request(new ParkRequest());
        rig.RunUntil(ServiceState.Ready, TimeSpan.FromSeconds(10));

        Assert.DoesNotContain(ServiceState.Fault, rig.StatesSeen);
    }

    /// <summary>
    /// Fable's S13 and decision 5 (2026-12-07): a park not ended in 60 s used to be
    /// reported as Fault, which takes nothing and sent no more Disengage, though the
    /// platform may be up. Now it is NotParked, says to check the MBC, and Disengage
    /// goes on for as long as the MBC reports itself up; once it parks, Ready.
    /// </summary>
    [Fact]
    public void A_park_not_ended_in_60_s_is_reported_as_not_parked_and_Disengage_goes_on()
    {
        var rig = new Rig();
        rig.Engage();
        rig.Mbc.IgnoresDisengage = true;

        rig.Request(new ParkRequest());
        var took = rig.RunUntil(ServiceState.NotParked, TimeSpan.FromSeconds(61));
        Assert.InRange(took.TotalSeconds, 60.0, 60.01);
        Assert.Contains("check the MBC", rig.Service.StatusWith(default, "").Detail);
        Assert.DoesNotContain(ServiceState.Fault, rig.StatesSeen);

        rig.Run(TimeSpan.FromSeconds(5));
        Assert.All(rig.Sent.TakeLast(5000), s => Assert.Equal(MotionCommand.Disengage, s.step.Command));
        Assert.Equal(MachineState.Engaged, rig.Mbc.State);

        rig.Mbc.IgnoresDisengage = false;
        rig.RunUntil(ServiceState.Ready, TimeSpan.FromSeconds(10));
    }


    // --------------------------------------------------------------- movements

    /// <summary>
    /// Fable's S10: the validator's warnings were dropped. 13 cm in 0.95 s asks the
    /// MBC's filter for 1.77 m/s^2 on surge, 89% of its 2 m/s^2 (in 1 s: under 80%); it
    /// is prepared, and Prepared says so.
    /// </summary>
    [Fact]
    public void A_movement_near_a_limit_is_prepared_and_Prepared_carries_the_warning()
    {
        var rig = new Rig();
        var movement = rig.Prepare(1, Lasting(0.95));

        Assert.Contains("Surge", movement.Warnings);
        Assert.Contains("acceleration", movement.Warnings);
        Assert.Equal(movement.Warnings, rig.Last<PreparedReply>().Warnings);

        rig.Prepare(2);
        Assert.Equal("", rig.Last<PreparedReply>().Warnings);
    }

    [Fact]
    public void A_movement_starts_on_the_grid_and_sends_its_table_frame_by_frame()
    {
        var rig = new Rig();
        rig.Engage();
        var movement = rig.Prepare(1);
        Assert.Equal(1, rig.Last<PreparedReply>().MovementId);

        var asked = rig.Now + TimeSpan.FromMilliseconds(50.3);
        rig.Request(new StartRequest(1, asked));
        rig.Step();
        var t0 = rig.Last<StartedReply>().T0;

        Assert.True(t0 >= asked && t0 - asked < Frame, $"T0 {t0} for {asked}");
        rig.RunUntil(ServiceState.Holding, TimeSpan.FromSeconds(3));

        foreach (var (at, step) in rig.Sent.Where(s => s.at >= t0 - Frame * 5))
        {
            int k = (int)Math.Round((at - t0).TotalMilliseconds);
            Assert.Equal(movement.Table[k], step.Pose);
        }

        var finished = Assert.Single(rig.Finished);
        Assert.True(finished.Completed);
        Assert.Equal(t0, finished.T0);
    }

    /// <summary>
    /// The next movement must start where the last one left the platform; the
    /// table's last frame is the plan's end point, so a client that chains plans
    /// by their end points is not refused.
    /// </summary>
    [Fact]
    public void A_table_ends_on_its_plan_s_end_point()
    {
        var movement = new MovementPreparer(LabSetup.Model, LabSetup.Envelope)
            .Prepare(PrepareRequest.For(1, LabSetup.Intended()), out _)!;

        foreach (var axis in Axes.All)
            Assert.Equal(movement.Plan.To[axis], movement.End[axis], 9);
    }

    [Fact]
    public void Movements_chain_end_to_start()
    {
        var rig = new Rig();
        rig.Engage();

        var out_ = rig.Prepare(1);
        rig.Start(1, TimeSpan.FromMilliseconds(50));
        rig.RunUntil(ServiceState.Holding, TimeSpan.FromSeconds(3));

        rig.Prepare(2, headingDegrees: 16.0 + 180.0, from: out_.Plan.To);
        rig.Start(2, TimeSpan.FromMilliseconds(50));
        rig.RunUntil(ServiceState.Holding, TimeSpan.FromSeconds(3));

        Assert.All(rig.Finished, f => Assert.True(f.Completed));
        Assert.Equal(2, rig.Finished.Count);
    }

    [Fact]
    public void Start_is_refused_for_a_movement_not_prepared_too_soon_or_from_elsewhere()
    {
        var rig = new Rig();
        rig.Engage();

        rig.Request(new StartRequest(1, rig.Now + TimeSpan.FromMilliseconds(50)));
        Assert.Contains("not prepared", rig.Last<RefusedReply>().Reason);

        rig.Prepare(1);
        rig.Request(new StartRequest(1, rig.Now + TimeSpan.FromMilliseconds(10)));
        Assert.Contains("ahead", rig.Last<RefusedReply>().Reason);

        rig.Prepare(2, from: LabSetup.Neutral + Pose6.Translation(0.05, 0, 0));
        rig.Request(new StartRequest(2, rig.Now + TimeSpan.FromMilliseconds(50)));
        Assert.Contains("holds", rig.Last<RefusedReply>().Reason);

        rig.Run(TimeSpan.FromMilliseconds(100));
        Assert.Equal(ServiceState.Holding, rig.Service.ReportedState);
    }

    [Fact]
    public void A_movement_beyond_the_limits_is_refused_when_prepared()
    {
        var far = new Simph.Core.Motion.MotionPlan(LabSetup.Neutral, LabSetup.Neutral + Pose6.Translation(0.4, 0, 0),
            TimeSpan.FromSeconds(2), Timestamp.Zero, LabSetup.Profile());

        var movement = new MovementPreparer(LabSetup.Model, LabSetup.Envelope)
            .Prepare(PrepareRequest.For(1, far), out string reason);

        Assert.Null(movement);
        Assert.Contains("Surge", reason, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Refused before the table is worked out, so a typing error costs nothing.</summary>
    [Fact]
    public void A_movement_longer_than_15_s_is_refused_at_once_when_prepared()
    {
        var request = new PrepareRequest(1, LabSetup.Neutral, LabSetup.Neutral + Pose6.Translation(0.13, 0, 0),
            TimeSpan.FromSeconds(1000), 3.0);

        var started = DateTime.UtcNow;
        var movement = new MovementPreparer(LabSetup.Model, LabSetup.Envelope).Prepare(request, out string reason);

        Assert.Null(movement);
        Assert.Contains("longer than the 15 s allowed", reason);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(1), "the table was worked out before the refusal");
    }


    // ------------------------------------------------------------- stopping

    /// <summary>A 1 s stimulus stopped halfway would brake from 1 s on for at least 1 s more: finishing is sooner.</summary>
    [Fact]
    public void Stop_late_in_a_movement_lets_it_finish_when_that_is_sooner_then_holds()
    {
        var rig = new Rig();
        rig.Engage();
        var movement = rig.Prepare(1);
        var t0 = rig.Start(1, TimeSpan.FromMilliseconds(50));

        rig.Run(TimeSpan.FromMilliseconds(500));
        rig.Request(new StopRequest());
        rig.RunUntil(ServiceState.Holding, TimeSpan.FromSeconds(3));

        Assert.Equal(1, rig.BrakesRequested);
        Assert.Contains("finishing is sooner", rig.LastBrakeRefusal);

        var finished = Assert.Single(rig.Finished);
        Assert.True(finished.Completed);
        Assert.False(finished.Stopped);
        Assert.Equal(movement.End, finished.EndPose);
        Assert.Equal(movement.End, rig.Sent.Last().step.Pose);
        Assert.True(rig.Now - t0 >= movement.Table.Duration);
    }

    private static Simph.Core.Motion.MotionPlan Lasting(double seconds) =>
        LabSetup.Stimulus(LabSetup.WidestHeadingDegrees, TimeSpan.FromSeconds(seconds));

    private static readonly TimeSpan BrakeLead = new ServiceTimings().BrakeLead;

    /// <summary>
    /// The developer's decision of 2026-12-07: a movement under way stops smoothly
    /// in 1-3 s. Stopped 5 s into 15 s, it brakes from 500 ms later and is at rest
    /// 1 s after that. What goes out is the movement's own table until the brake
    /// is swapped in and the brake's after; the two tables are the same up to two
    /// frames before the brake point, so nothing jumps (the rig checks every slot).
    /// </summary>
    [Fact]
    public void Stop_during_a_long_movement_brakes_it_to_rest_then_holds()
    {
        var rig = new Rig();
        rig.Engage();
        var movement = rig.Prepare(1, Lasting(15));
        var t0 = rig.Start(1, TimeSpan.FromMilliseconds(50));
        rig.Run(TimeSpan.FromSeconds(5));

        var stoppedAt = rig.Now;
        rig.Request(new StopRequest());
        rig.RunUntil(ServiceState.Holding, TimeSpan.FromSeconds(5));
        var heldAt = rig.Now - Frame;

        var brake = rig.LastBrake;
        Assert.True(brake != null, rig.LastBrakeRefusal);
        Assert.Same(movement, brake!.Stops);

        var brakePoint = stoppedAt + BrakeLead;
        int brakeFrame = (int)((brakePoint - t0).Ticks / Frame.Ticks);
        Assert.Equal(TimeSpan.FromSeconds(1), t0 + brake.Plan.Duration - brakePoint);
        Assert.Equal(t0 + brake.Table.Duration, heldAt);

        var swappedAt = stoppedAt + rig.BrakeTakes;
        foreach (var (at, step) in rig.Sent.Where(s => s.at >= t0 && s.at < heldAt))
        {
            int k = (int)((at - t0).Ticks / Frame.Ticks);
            Assert.Equal(at < swappedAt ? movement.Table[k] : brake.Table[k], step.Pose);
        }

        for (int k = 0; k <= brakeFrame - 2; k++)
            AssertClose(movement.Table[k], brake.Table[k], 1e-12, $"frame {k}");

        var finished = Assert.Single(rig.Finished);
        Assert.True(finished.Stopped);
        Assert.False(finished.Completed);
        Assert.Equal(brake.End, finished.EndPose);
        Assert.Equal(brake.End, rig.Sent.Last().step.Pose);
        Assert.InRange(brake.End.Surge - movement.Plan.From.Surge, 0.001, movement.End.Surge - movement.Plan.From.Surge - 0.01);
    }

    /// <summary>
    /// How hard the command accelerates through the brake, from the frames sent: no
    /// spike where the brake is swapped in or where it begins, and no harder than the
    /// return's 0.25 m/s^2 that the brake's plan keeps to (measured 0.021 here, the
    /// plan's own peak 0.020).
    ///
    /// Not counted: the last frame, which a compensated table sets to the end point
    /// (<c>CompensatedMotion.CommandAt</c>). The drives' compensation smooths its lead
    /// over 9.9 ms, which leaves it about (9.9 ms)^2 x 107 ms x the brake's final
    /// jerk short of the end, so the last frame steps 0.87 um. The movement's own
    /// last frame steps 22 um the same way.
    /// </summary>
    [Fact]
    public void Through_a_brake_the_command_accelerates_no_harder_than_the_return_s_limit()
    {
        var rig = new Rig();
        rig.Engage();
        var movement = rig.Prepare(1, Lasting(15));
        var t0 = rig.Start(1, TimeSpan.FromMilliseconds(50));
        rig.Run(TimeSpan.FromSeconds(5));

        var stoppedAt = rig.Now;
        rig.Request(new StopRequest());
        rig.RunUntil(ServiceState.Holding, TimeSpan.FromSeconds(5));
        rig.Run(TimeSpan.FromMilliseconds(200));

        var lastFrame = t0 + rig.LastBrake!.Table.Duration - Frame;
        var poses = rig.Sent.Where(s => s.at >= stoppedAt - TimeSpan.FromMilliseconds(200) && s.at < lastFrame)
            .Select(s => s.step.Pose).ToList();
        double largest = 0;

        for (int i = 1; i + 1 < poses.Count; i++)
            largest = Math.Max(largest, Length(poses[i + 1] - poses[i] * 2.0 + poses[i - 1]) / (Frame.TotalSeconds * Frame.TotalSeconds));

        Assert.True(largest <= new ReturnLimits().PeakAccelerationMps2, $"the command accelerated at {largest:F3} m/s^2 through the brake");

        double lastStep = Length(rig.LastBrake.Table[rig.LastBrake.Table.Count - 1] - rig.LastBrake.Table[rig.LastBrake.Table.Count - 2]);
        double movementLastStep = Length(movement.Table[movement.Table.Count - 1] - movement.Table[movement.Table.Count - 2]);
        Assert.True(lastStep < 2e-6 && lastStep < movementLastStep / 10,
            $"the brake's last frame steps {lastStep * 1e6:F2} um, the movement's {movementLastStep * 1e6:F2} um");
    }

    private static double Length(Pose6 p) => Math.Sqrt(p.Surge * p.Surge + p.Sway * p.Sway + p.Heave * p.Heave);

    [Fact]
    public void Park_during_a_long_movement_brakes_it_then_returns_to_neutral_and_disengages()
    {
        var rig = new Rig();
        rig.Engage();
        rig.Prepare(1, Lasting(15));
        var t0 = rig.Start(1, TimeSpan.FromMilliseconds(50));
        rig.Run(TimeSpan.FromSeconds(3));

        rig.Request(new ParkRequest());
        rig.RunUntil(ServiceState.Parking, TimeSpan.FromSeconds(3));
        Assert.True(Assert.Single(rig.Finished).Stopped);

        rig.RunUntil(ServiceState.Ready, TimeSpan.FromSeconds(20));

        var firstDisengage = rig.Sent.First(s => s.step.Command == MotionCommand.Disengage);
        Assert.Equal(1, rig.ReturnsRequested);
        Assert.Equal(LabSetup.Neutral, firstDisengage.step.Pose);
        Assert.True(firstDisengage.at - t0 < TimeSpan.FromSeconds(8), $"disengaged {(firstDisengage.at - t0).TotalSeconds:F1} s after T0");
    }

    /// <summary>
    /// A brake is taken only while the slot that takes it is at least two frames
    /// before the brake point (see <see cref="MotionService.OfferBrake"/>); one ready
    /// later is dropped and the movement finishes.
    /// </summary>
    [Theory]
    [InlineData(498, true)]
    [InlineData(499, false)]
    public void A_brake_ready_two_frames_before_its_point_is_taken_and_one_later_is_dropped(int prepareMs, bool taken)
    {
        var rig = new Rig { BrakeTakes = TimeSpan.FromMilliseconds(prepareMs) };
        rig.Engage();
        var movement = rig.Prepare(1, Lasting(5));
        rig.Start(1, TimeSpan.FromMilliseconds(50));
        rig.Run(TimeSpan.FromSeconds(1));

        rig.Request(new StopRequest());
        rig.RunUntil(ServiceState.Holding, TimeSpan.FromSeconds(6));

        var finished = Assert.Single(rig.Finished);
        Assert.Equal(taken, finished.Stopped);
        Assert.Equal(!taken, finished.Completed);
        Assert.Equal(taken ? rig.LastBrake!.End : movement.End, rig.Sent.Last().step.Pose);
    }

    /// <summary>
    /// Nobody is left to see the stimulus out, so it stops; the platform then holds
    /// where it stopped, and parks through neutral 10 s after the client was lost.
    /// </summary>
    [Fact]
    public void A_client_lost_during_a_long_movement_brakes_it_holds_10_s_then_parks()
    {
        var rig = new Rig();
        rig.Engage();
        rig.Prepare(1, Lasting(15));
        rig.Start(1, TimeSpan.FromMilliseconds(50));
        rig.Run(TimeSpan.FromSeconds(3));

        rig.ClientSendsHeartbeats = false;
        var lostAround = rig.Now;

        rig.RunUntil(ServiceState.Holding, TimeSpan.FromSeconds(3));
        var finished = Assert.Single(rig.Finished);
        Assert.True(finished.Stopped);

        rig.Run(lostAround + TimeSpan.FromSeconds(10) - rig.Now);
        Assert.Equal(MachineState.Engaged, rig.Mbc.State);
        Assert.Equal(finished.EndPose, rig.Sent.Last().step.Pose);

        rig.RunUntil(ServiceState.Ready, TimeSpan.FromSeconds(15));
        Assert.Equal(1, rig.ReturnsRequested);
    }

    // ------------------------------------------------------------ the step guard

    /// <summary>
    /// Fable's S2, decision 6 of 2026-12-07: a service that jumps 5 cm mid-movement
    /// (made so here on purpose) never reaches the MBC. The guard holds the last pose
    /// it let through until the MBC is READY, the service disengages at once with no
    /// return, and the movement is reported cut short.
    /// </summary>
    [Theory]
    [InlineData(0.05)]
    [InlineData(double.NaN)]
    public void A_service_that_jumps_is_held_where_it_was_and_the_platform_parked_from_there(double jumpMetres)
    {
        var rig = new Rig();
        rig.Engage();
        rig.Prepare(1, Lasting(5));
        var t0 = rig.Start(1, TimeSpan.FromMilliseconds(50));
        rig.Run(TimeSpan.FromSeconds(1));

        var jumpAt = rig.Now;
        rig.Corrupt = (at, step) => at >= jumpAt ? new SendStep(step.Command, step.Pose + Pose6.Translation(jumpMetres, 0, 0)) : step;
        var lastGood = rig.Sent.Last().step.Pose;

        rig.RunUntil(ServiceState.Ready, TimeSpan.FromSeconds(10));

        Assert.Contains("stepped", rig.GuardTripped);
        Assert.Equal(0, rig.ReturnsRequested);

        var finished = Assert.Single(rig.Finished);
        Assert.False(finished.Completed);
        Assert.False(finished.Stopped);

        // Every pose the MBC got while it was up is the one held.
        Assert.All(rig.Sent.Where(s => s.at >= jumpAt && s.step.Command == MotionCommand.Disengage),
            s => Assert.Equal(lastGood, s.step.Pose));
        Assert.True(rig.Sent.First(s => s.step.Command == MotionCommand.Disengage).at - jumpAt <= TimeSpan.FromMilliseconds(2));
    }

    /// <summary>
    /// The guard checks only once a pose has gone out with the MBC known to be
    /// ENGAGED, stops checking when it is not, and passes every command.
    /// </summary>
    [Fact]
    public void The_step_guard_checks_only_while_the_MBC_is_engaged_and_has_been_sent_to()
    {
        var guard = new StepGuard(AllowedStep);
        var neutral = LabSetup.Neutral;
        var away = neutral + Pose6.Translation(0.1, 0, 0);

        // Found up 10 cm out: the first step to where it is passes.
        Assert.Equal(neutral, guard.Pass(new SendStep(MotionCommand.Null, neutral), null, out var tripped).Pose);
        Assert.Equal(away, guard.Pass(new SendStep(MotionCommand.Null, away), MachineState.Engaged, out tripped).Pose);
        Assert.Null(tripped);

        // Now armed: back to neutral in one frame is caught, and held from then on.
        var held = guard.Pass(new SendStep(MotionCommand.Disengage, neutral), MachineState.Engaged, out tripped);
        Assert.NotNull(tripped);
        Assert.Equal(away, held.Pose);
        Assert.Equal(MotionCommand.Disengage, held.Command);
        Assert.True(guard.Holding);
        Assert.Equal(away, guard.Pass(new SendStep(MotionCommand.Disengage, away + Pose6.Translation(0.0001, 0, 0)),
            MachineState.Engaged, out tripped).Pose);
        Assert.Null(tripped);

        // Parked: nothing is held or checked until the next ENGAGED and the pose after it.
        Assert.Equal(neutral, guard.Pass(new SendStep(MotionCommand.Null, neutral), MachineState.Ready, out tripped).Pose);
        Assert.False(guard.Holding);
        Assert.Equal(away, guard.Pass(new SendStep(MotionCommand.Null, away), MachineState.Engaged, out tripped).Pose);
        Assert.Null(tripped);
    }

    private static void AssertClose(Pose6 expected, Pose6 actual, double tolerance, string what)
    {
        foreach (var axis in Axes.All)
        {
            if (Math.Abs(expected[axis] - actual[axis]) > tolerance)
                Assert.Fail($"{what}: {axis} is {actual[axis]:R}, expected {expected[axis]:R}");
        }
    }

    [Fact]
    public void Stop_before_T0_cancels_the_movement_and_nothing_moves()
    {
        var rig = new Rig();
        rig.Engage();
        rig.Prepare(1);
        rig.Start(1, TimeSpan.FromMilliseconds(500));

        rig.Run(TimeSpan.FromMilliseconds(100));
        rig.Request(new StopRequest());
        rig.Run(TimeSpan.FromSeconds(2));

        var finished = Assert.Single(rig.Finished);
        Assert.False(finished.Began);
        Assert.All(rig.Sent.TakeLast(2000), s => Assert.Equal(LabSetup.Neutral, s.step.Pose));
        Assert.Equal(ServiceState.Holding, rig.Service.ReportedState);
    }

    [Fact]
    public void Park_during_a_movement_parks_once_it_is_done()
    {
        var rig = new Rig();
        rig.Engage();
        var movement = rig.Prepare(1);
        var t0 = rig.Start(1, TimeSpan.FromMilliseconds(50));

        rig.Run(TimeSpan.FromMilliseconds(400));
        rig.Request(new ParkRequest());
        rig.RunUntil(ServiceState.Parking, TimeSpan.FromSeconds(3));
        Assert.True(Assert.Single(rig.Finished).Completed);

        rig.RunUntil(ServiceState.Ready, TimeSpan.FromSeconds(15));

        // The movement ended 13 cm out, so the platform came back before Disengage.
        var firstDisengage = rig.Sent.First(s => s.step.Command == MotionCommand.Disengage);
        Assert.True(firstDisengage.at - t0 >= movement.Table.Duration + TimeSpan.FromSeconds(2));
        Assert.Equal(LabSetup.Neutral, firstDisengage.step.Pose);
    }


    // ------------------------------------- parking from away from neutral

    /// <summary>
    /// Measured 2026-11-30: from 13 cm out the MBC's own park sends each leg home
    /// on its own and turns the platform by up to 1.5 deg on the way. So the
    /// daemon brings it back on a straight line first.
    /// </summary>
    [Fact]
    public void Park_away_from_neutral_returns_there_first_and_then_disengages()
    {
        var rig = new Rig();
        rig.Engage();
        var movement = rig.Prepare(1);
        rig.Start(1, TimeSpan.FromMilliseconds(50));
        rig.RunUntil(ServiceState.Holding, TimeSpan.FromSeconds(3));

        var parkAt = rig.Now;
        rig.Request(new ParkRequest());
        rig.Step();
        Assert.Equal(ServiceState.Parking, rig.Service.ReportedState);
        Assert.Equal(1, rig.ReturnsRequested);

        // While it returns, a second Park and a new movement are refused.
        rig.Request(new ParkRequest());
        Assert.Equal("already parking", rig.Last<RefusedReply>().Reason);
        rig.Offer(rig.Preparer.Prepare(PrepareRequest.For(2, LabSetup.Intended()), out _)!);
        Assert.Equal(MessageType.Prepare, rig.Last<RefusedReply>().Request);

        while (rig.Mbc.State != MachineState.Parking) rig.Step();

        var back = rig.LastReturn!;
        Assert.Equal(ReturnToNeutral.Duration(movement.End, LabSetup.Neutral, LabSetup.Profile(), new ReturnLimits()), back.Plan.Duration);
        Assert.Equal(movement.End, back.Plan.From);

        // Asked for in the slot of the Park, offered in the next, sent table and all.
        var firstDisengage = rig.Sent.First(s => s.step.Command == MotionCommand.Disengage);
        Assert.Equal(LabSetup.Neutral, firstDisengage.step.Pose);
        Assert.Equal(back.Table.Duration + Frame, firstDisengage.at - parkAt);

        // The simulated platform trails its commands by 100 ms; it is home all the same.
        var off = rig.Mbc.Pose - LabSetup.Neutral;
        Assert.True(Math.Sqrt(off.Surge * off.Surge + off.Sway * off.Sway + off.Heave * off.Heave) < 0.002, $"{rig.Mbc.Pose}");

        rig.RunUntil(ServiceState.Ready, TimeSpan.FromSeconds(10));
        Assert.Single(rig.Finished);
    }

    [Fact]
    public void Park_at_neutral_disengages_at_once()
    {
        var rig = new Rig();
        rig.Engage();

        rig.Request(new ParkRequest());
        rig.Step();

        Assert.Equal(MotionCommand.Disengage, rig.Sent.Last().step.Command);
        Assert.Equal(0, rig.ReturnsRequested);
    }

    /// <summary>The return is a help, not a condition: without it the MBC parks as it always did.</summary>
    [Fact]
    public void A_return_not_prepared_in_time_leaves_the_park_to_the_MBC()
    {
        var rig = new Rig { PreparesReturns = false };
        rig.Engage();
        var movement = rig.Prepare(1);
        rig.Start(1, TimeSpan.FromMilliseconds(50));
        rig.RunUntil(ServiceState.Holding, TimeSpan.FromSeconds(3));

        var parkAt = rig.Now;
        rig.Request(new ParkRequest());
        while (rig.Mbc.State != MachineState.Parking) rig.Step();

        var firstDisengage = rig.Sent.First(s => s.step.Command == MotionCommand.Disengage);
        Assert.Equal(movement.End, firstDisengage.step.Pose);
        Assert.InRange((firstDisengage.at - parkAt).TotalSeconds, 1.0, 1.01);
        rig.RunUntil(ServiceState.Ready, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void A_fault_during_the_return_is_reported_and_no_movement_is()
    {
        var rig = new Rig();
        rig.Engage();
        rig.Prepare(1);
        rig.Start(1, TimeSpan.FromMilliseconds(50));
        rig.RunUntil(ServiceState.Holding, TimeSpan.FromSeconds(3));

        rig.Request(new ParkRequest());
        rig.Run(TimeSpan.FromMilliseconds(500));
        rig.Mbc.InjectFault(MachineState.Fault2, rig.Now);
        rig.RunUntil(ServiceState.Fault, TimeSpan.FromMilliseconds(10));

        Assert.Single(rig.Finished);
    }

    [Theory]
    [InlineData(0.13, 0.0, 2.132)]    // the lab's 13 cm: translation decides
    [InlineData(0.01, 0.0, 2.0)]      // a short way: the minimum
    [InlineData(0.0, 16.0, 3.053)]    // 16 deg of yaw: the rotation decides
    public void The_return_is_as_long_as_its_peak_accelerations_allow(double metres, double yawDegrees, double seconds)
    {
        var from = LabSetup.Neutral + Pose6.Translation(metres, 0, 0) + new Pose6(0, 0, yawDegrees * Math.PI / 180.0, 0, 0, 0);

        var duration = ReturnToNeutral.Duration(from, LabSetup.Neutral, LabSetup.Profile(), new ReturnLimits());

        Assert.Equal(seconds, duration.TotalSeconds, 3);
    }


    // ------------------------------------------------------------ the client

    /// <summary>
    /// The developer's choice, 2026-11-29: hold 10 s for the client to come
    /// back, then park; from 13 cm out that park returns to neutral first.
    /// </summary>
    [Fact]
    public void A_client_lost_mid_movement_lets_it_finish_holds_10_s_then_parks_through_neutral()
    {
        var rig = new Rig();
        rig.Engage();
        var movement = rig.Prepare(1);
        rig.Start(1, TimeSpan.FromMilliseconds(50));
        rig.Run(TimeSpan.FromMilliseconds(300));

        rig.ClientSendsHeartbeats = false;
        var lostAround = rig.Now;

        rig.RunUntil(ServiceState.Holding, TimeSpan.FromSeconds(3));
        Assert.True(Assert.Single(rig.Finished).Completed);

        rig.Run(lostAround + TimeSpan.FromSeconds(10) - rig.Now);
        Assert.Equal(MachineState.Engaged, rig.Mbc.State);
        Assert.Equal(movement.End, rig.Sent.Last().step.Pose);

        rig.Run(TimeSpan.FromSeconds(1));
        Assert.Equal(ServiceState.Parking, rig.Service.ReportedState);
        Assert.Equal(MachineState.Engaged, rig.Mbc.State);

        rig.Run(TimeSpan.FromSeconds(2));
        Assert.Equal(MachineState.Parking, rig.Mbc.State);
        Assert.Equal(1, rig.ReturnsRequested);
        rig.RunUntil(ServiceState.Ready, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void A_client_that_comes_back_within_10_s_keeps_the_platform_up()
    {
        var rig = new Rig();
        rig.Engage();

        rig.ClientSendsHeartbeats = false;
        rig.Run(TimeSpan.FromSeconds(4));
        rig.ClientSendsHeartbeats = true;
        rig.Run(TimeSpan.FromSeconds(15));

        Assert.Equal(ServiceState.Holding, rig.Service.ReportedState);
        Assert.Equal(MachineState.Engaged, rig.Mbc.State);
    }

    [Fact]
    public void A_client_lost_before_T0_cancels_the_start()
    {
        var rig = new Rig();
        rig.Engage();
        rig.Prepare(1);
        rig.Start(1, TimeSpan.FromSeconds(2));

        rig.Service.ClientDisconnected(rig.Now);
        rig.ClientSendsHeartbeats = false;
        rig.Run(TimeSpan.FromSeconds(3));

        Assert.False(Assert.Single(rig.Finished).Began);
        Assert.All(rig.Sent.TakeLast(3000), s => Assert.Equal(LabSetup.Neutral, s.step.Pose));
    }

    /// <summary>Any message from the client counts as its return, not only a heartbeat.</summary>
    [Fact]
    public void A_client_heard_from_again_is_back_and_the_park_is_off()
    {
        var rig = new Rig();
        rig.Engage();
        rig.ClientSendsHeartbeats = false;
        rig.Service.ClientDisconnected(rig.Now);
        rig.Run(TimeSpan.FromSeconds(2));

        var movement = rig.Preparer.Prepare(PrepareRequest.For(1, LabSetup.Intended()), out _)!;
        rig.Offer(movement);
        rig.ClientSendsHeartbeats = true;

        Assert.IsType<PreparedReply>(rig.Replies.Last());
        rig.Run(TimeSpan.FromSeconds(12));
        Assert.Equal(ServiceState.Holding, rig.Service.ReportedState);
    }


    // ------------------------------------------------- prepared and dropped

    /// <summary>
    /// Decision 9 of 2026-12-07: a prepared movement used to vanish with only
    /// preparedMovementId 0 in the status to say so. Now every one ends in Started
    /// or Dropped, with the reason.
    /// </summary>
    [Fact]
    public void A_prepared_movement_dropped_by_Stop_a_newer_one_or_Park_says_so()
    {
        var rig = new Rig();
        rig.Engage();

        rig.Prepare(1);
        rig.Request(new StopRequest());
        var stopped = rig.Last<DroppedReply>();
        Assert.Equal((1, "stopped"), (stopped.MovementId, stopped.Reason));

        rig.Prepare(2);
        rig.Prepare(3);
        var replaced = rig.Last<DroppedReply>();
        Assert.Equal((2, "replaced by movement 3"), (replaced.MovementId, replaced.Reason));

        rig.Request(new ParkRequest());
        var parked = rig.Last<DroppedReply>();
        Assert.Equal(3, parked.MovementId);
        Assert.Contains("park requested", parked.Reason);

        Assert.Equal(3, rig.Replies.OfType<DroppedReply>().Count());
        Assert.Equal(0, rig.Service.StatusWith(default, "").PreparedMovementId);
    }

    [Fact]
    public void A_movement_prepared_before_a_fault_is_dropped_and_cannot_start_after_the_next_Engage()
    {
        var rig = new Rig();
        rig.Engage();
        rig.Prepare(1);

        rig.Mbc.InjectFault(MachineState.Fault2, rig.Now);
        rig.RunUntil(ServiceState.Fault, TimeSpan.FromMilliseconds(10));
        var dropped = rig.Last<DroppedReply>();
        Assert.Equal(1, dropped.MovementId);
        Assert.Contains("faulted", dropped.Reason);

        rig.Mbc.ClearFault(rig.Now);
        rig.RunUntil(ServiceState.Ready, TimeSpan.FromMilliseconds(10));
        rig.Engage();

        rig.Request(new StartRequest(1, rig.Now + TimeSpan.FromMilliseconds(100)));
        Assert.Contains("not prepared", rig.Last<RefusedReply>().Reason);
    }

    [Fact]
    public void A_movement_prepared_by_a_client_that_goes_silent_is_dropped_to_it_at_once()
    {
        var rig = new Rig();
        rig.Engage();
        rig.Prepare(1);

        rig.ClientSendsHeartbeats = false;
        rig.Run(TimeSpan.FromSeconds(1));

        var dropped = rig.Last<DroppedReply>();
        Assert.Equal((1, "client silent"), (dropped.MovementId, dropped.Reason));
    }

    /// <summary>A reply to a closed connection is lost: the next client to connect hears of it.</summary>
    [Fact]
    public void A_movement_prepared_by_a_client_whose_connection_closed_is_dropped_to_the_next_client()
    {
        var rig = new Rig();
        rig.Engage();
        rig.Prepare(1);

        rig.ClientSendsHeartbeats = false;
        rig.Service.ClientDisconnected(rig.Now);
        rig.Run(TimeSpan.FromSeconds(1));
        Assert.Empty(rig.Replies.OfType<DroppedReply>());
        Assert.Equal(0, rig.Service.StatusWith(default, "").PreparedMovementId);

        rig.Service.ClientConnected(rig.Now);
        rig.ClientSendsHeartbeats = true;
        rig.Step();

        var dropped = Assert.Single(rig.Replies.OfType<DroppedReply>());
        Assert.Equal((1, "the client's connection closed"), (dropped.MovementId, dropped.Reason));
    }

    [Fact]
    public void A_started_movement_is_not_dropped()
    {
        var rig = new Rig();
        rig.Engage();
        rig.Prepare(1);
        rig.Start(1, TimeSpan.FromMilliseconds(50));
        rig.RunUntil(ServiceState.Holding, TimeSpan.FromSeconds(3));

        Assert.Empty(rig.Replies.OfType<DroppedReply>());
    }


    // ------------------------------------------------------------- the MBC

    [Fact]
    public void A_fault_ends_the_movement_as_incomplete()
    {
        var rig = new Rig();
        rig.Engage();
        rig.Prepare(1);
        rig.Start(1, TimeSpan.FromMilliseconds(50));
        rig.Run(TimeSpan.FromMilliseconds(400));

        rig.Mbc.InjectFault(MachineState.Fault2, rig.Now);
        rig.RunUntil(ServiceState.Fault, TimeSpan.FromMilliseconds(10));

        var finished = Assert.Single(rig.Finished);
        Assert.True(finished.Began);
        Assert.False(finished.Completed);

        rig.Request(new EngageRequest());
        Assert.Equal(MessageType.Engage, rig.Last<RefusedReply>().Request);

        rig.Mbc.ClearFault(rig.Now);
        rig.RunUntil(ServiceState.Ready, TimeSpan.FromMilliseconds(10));
    }

    [Fact]
    public void A_silent_MBC_is_reported_and_the_stream_goes_on()
    {
        var rig = new Rig();
        rig.Engage();

        rig.MbcAnswers = false;
        rig.Run(TimeSpan.FromSeconds(1.5));

        Assert.Equal(ServiceState.NoMachine, rig.Service.ReportedState);
        Assert.Equal(LabSetup.Neutral, rig.Sent.Last().step.Pose);

        rig.MbcAnswers = true;
        rig.Run(TimeSpan.FromMilliseconds(5));
        Assert.Equal(ServiceState.Holding, rig.Service.ReportedState);
    }

    /// <summary>
    /// A platform engaged by something else when the daemon starts is brought
    /// down from where it is, not first pulled to neutral. The daemon's very first
    /// packet goes out before the MBC has said anything, so it carries neutral: a
    /// step of 5 cm here, which the step check of the other tests would refuse. It
    /// is pinned down here rather than hidden. On the machine a platform still
    /// engaged when the daemon starts would need another program streaming to the
    /// MBC until 50 ms before, which the MBC's timeout and the host port the
    /// daemon takes make unlikely [assumed, not measured].
    /// </summary>
    [Fact]
    public void A_platform_found_engaged_is_parked_from_where_it_is()
    {
        var start = new Timestamp(20_000_000_000);
        var mbc = new SimulatedMbc();
        var elsewhere = LabSetup.Neutral + Pose6.Translation(0.05, 0.02, 0);

        // Engaged by another stream that stopped 1 ms before the daemon's first packet.
        var t = start - TimeSpan.FromMilliseconds(13_001);
        mbc.Receive(MotionCommand.Engage, elsewhere, t);
        for (int ms = 1; ms <= 13_000; ms++)
            mbc.Receive(MotionCommand.Null, elsewhere, t + TimeSpan.FromMilliseconds(ms));
        Assert.Equal(MachineState.Engaged, mbc.State);

        var rig = new Rig(mbc, checksSteps: false, start: start);
        rig.Run(TimeSpan.FromMilliseconds(5));

        Assert.Equal(MachineState.Parking, mbc.State);
        Assert.Equal(LabSetup.Neutral, rig.Sent[0].step.Pose);
        Assert.All(rig.Sent.Skip(1), s => Assert.True(Math.Abs(s.step.Pose.Surge - elsewhere.Surge) < 1e-3));
        rig.RunUntil(ServiceState.Ready, TimeSpan.FromSeconds(10));
    }

    /// <summary>
    /// Finding 4 of the review of 2026-12-01: Start went through with the MBC's
    /// replies stopped, as long as the silence was under the second after which
    /// the service says NoMachine.
    /// </summary>
    [Fact]
    public void Start_is_refused_while_the_MBC_has_been_quiet_for_part_of_a_second()
    {
        var rig = new Rig();
        rig.Engage();
        rig.Prepare(1);

        rig.MbcAnswers = false;
        rig.Run(TimeSpan.FromMilliseconds(300));
        Assert.Equal(ServiceState.Holding, rig.Service.ReportedState);

        rig.Request(new StartRequest(1, rig.Now + TimeSpan.FromMilliseconds(100)));

        var refused = rig.Last<RefusedReply>();
        Assert.Equal(MessageType.Start, refused.Request);
        Assert.Contains("ms old", refused.Reason);
        rig.Run(TimeSpan.FromMilliseconds(200));
        Assert.Empty(rig.Finished);
    }


    // ------------------------------------------------------- the request table

    private static Rig InState(ServiceState state)
    {
        var rig = new Rig();

        switch (state)
        {
            case ServiceState.Ready:
                break;

            case ServiceState.Engaging:
                rig.Request(new EngageRequest());
                rig.Run(TimeSpan.FromSeconds(1));
                break;

            case ServiceState.Holding:
                rig.Engage();
                break;

            case ServiceState.Moving:
                rig.Engage();
                rig.Prepare(1);
                rig.Start(1, TimeSpan.FromMilliseconds(50));
                rig.Run(TimeSpan.FromMilliseconds(100));
                break;

            case ServiceState.Parking:
                rig.Engage();
                rig.Prepare(1);
                rig.Start(1, TimeSpan.FromMilliseconds(50));
                rig.RunUntil(ServiceState.Holding, TimeSpan.FromSeconds(3));
                rig.Request(new ParkRequest());
                rig.Step();
                break;

            case ServiceState.Fault:
                rig.Engage();
                rig.Mbc.InjectFault(MachineState.Fault2, rig.Now);
                rig.RunUntil(ServiceState.Fault, TimeSpan.FromMilliseconds(10));
                break;

            case ServiceState.NoMachine:
                rig.Engage();
                rig.MbcAnswers = false;
                rig.Run(TimeSpan.FromSeconds(1.5));
                break;

            case ServiceState.NotParked:
                rig.Engage();
                rig.Mbc.IgnoresDisengage = true;
                rig.Request(new ParkRequest());
                rig.RunUntil(ServiceState.NotParked, TimeSpan.FromSeconds(61));
                break;
        }

        Assert.Equal(state, rig.Service.ReportedState);
        rig.Replies.Clear();
        return rig;
    }

    public static IEnumerable<object[]> EveryStateAndRequest()
    {
        var requests = new[] { MessageType.Engage, MessageType.Prepare, MessageType.Start, MessageType.Stop, MessageType.Park };

        foreach (ServiceState state in Enum.GetValues(typeof(ServiceState)))
        foreach (var request in requests)
            yield return new object[] { state, request };
    }

    /// <summary>The service refuses exactly what <see cref="RequestRules"/> refuses, in its words.</summary>
    [Theory]
    [MemberData(nameof(EveryStateAndRequest))]
    public void Each_state_refuses_what_the_request_table_refuses(ServiceState state, MessageType request)
    {
        var rig = InState(state);
        const int id = 9;

        switch (request)
        {
            case MessageType.Engage: rig.Request(new EngageRequest()); break;
            case MessageType.Stop: rig.Request(new StopRequest()); break;
            case MessageType.Park: rig.Request(new ParkRequest()); break;
            case MessageType.Start: rig.Request(new StartRequest(id, rig.Now + TimeSpan.FromMilliseconds(100))); break;

            case MessageType.Prepare:
                var movement = rig.Preparer.Prepare(PrepareRequest.For(id, LabSetup.Intended()), out string reason);
                Assert.True(movement != null, reason);
                rig.Offer(movement!);
                break;
        }

        string tableSays = RequestRules.Refusal(state, request);
        bool refusedByTable = rig.Replies.OfType<RefusedReply>().Any(r => r.Request == request && r.Reason == tableSays);

        Assert.Equal(!RequestRules.Accepts(state, request), refusedByTable);
    }

    [Fact]
    public void A_movement_prepared_while_a_park_waits_for_the_one_under_way_is_refused()
    {
        var rig = new Rig();
        rig.Engage();
        rig.Prepare(1);
        rig.Start(1, TimeSpan.FromMilliseconds(50));
        rig.Run(TimeSpan.FromMilliseconds(100));
        rig.Request(new ParkRequest());

        var second = rig.Preparer.Prepare(PrepareRequest.For(2, LabSetup.Intended()), out _);
        rig.Offer(second!);

        var refused = rig.Last<RefusedReply>();
        Assert.Equal(MessageType.Prepare, refused.Request);
        Assert.Equal(2, refused.MovementId);
        Assert.Contains("parks once movement 1 is done", refused.Reason);
    }


    // -------------------------------------------------------------- idleness

    /// <summary>The daemon exits once the platform has been down with no client for a while.</summary>
    [Fact]
    public void The_service_counts_time_idle_only_while_down_with_no_client()
    {
        var rig = new Rig();
        rig.Run(TimeSpan.FromSeconds(1));
        Assert.Equal(TimeSpan.Zero, rig.Service.IdleFor);

        // Up with no client is not idle: the platform is the daemon's to bring down.
        rig.Engage();
        rig.ClientSendsHeartbeats = false;
        rig.Service.ClientDisconnected(rig.Now);
        rig.Run(TimeSpan.FromSeconds(2));
        Assert.Equal(TimeSpan.Zero, rig.Service.IdleFor);
        Assert.False(rig.Service.IsDown);

        // The hold of 10 s runs out, the platform parks, and only then idleness counts.
        rig.RunUntil(ServiceState.Ready, TimeSpan.FromSeconds(30));
        Assert.True(rig.Service.IsDown);
        rig.Run(TimeSpan.FromSeconds(3));
        Assert.InRange(rig.Service.IdleFor.TotalSeconds, 2.99, 3.01);

        rig.Service.ClientConnected(rig.Now);
        rig.Step();
        Assert.Equal(TimeSpan.Zero, rig.Service.IdleFor);
    }
}
