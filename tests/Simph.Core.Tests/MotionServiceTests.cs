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

    /// <summary>The service, the simulated MBC and a client that sends heartbeats, in lockstep.</summary>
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

        private Timestamp _lastHeartbeat;
        private Timestamp _lastReply;
        private MachineState? _replyState;
        private Pose6? _replyPose;
        private PreparedMovement? _return;

        public Rig(SimulatedMbc? mbc = null)
        {
            Mbc = mbc ?? new SimulatedMbc();
            Return = new ReturnToNeutral(LabSetup.Neutral, Preparer);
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

            var age = _replyState == null ? TimeSpan.MaxValue : Now - _lastReply;
            var step = Service.Tick(Now, new MachineReading(_replyState, true, _replyPose, age));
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

            Mbc.Receive(step.Command, step.Pose, Now);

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


    // --------------------------------------------------------------- movements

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


    // ------------------------------------------------------------- stopping

    [Fact]
    public void Stop_during_a_movement_lets_it_finish_then_holds()
    {
        var rig = new Rig();
        rig.Engage();
        var movement = rig.Prepare(1);
        var t0 = rig.Start(1, TimeSpan.FromMilliseconds(50));

        rig.Run(TimeSpan.FromMilliseconds(500));
        rig.Request(new StopRequest());
        rig.RunUntil(ServiceState.Holding, TimeSpan.FromSeconds(3));

        Assert.True(Assert.Single(rig.Finished).Completed);
        Assert.Equal(movement.End, rig.Sent.Last().step.Pose);
        Assert.True(rig.Now - t0 >= movement.Table.Duration);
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
    /// down from where it is, not first pulled to neutral.
    /// </summary>
    [Fact]
    public void A_platform_found_engaged_is_parked_from_where_it_is()
    {
        var mbc = new SimulatedMbc();
        var t = new Timestamp(1_000_000_000);
        var elsewhere = LabSetup.Neutral + Pose6.Translation(0.05, 0.02, 0);

        mbc.Receive(MotionCommand.Engage, elsewhere, t);
        for (int ms = 1; ms <= 13_000; ms++)
            mbc.Receive(MotionCommand.Null, elsewhere, t + TimeSpan.FromMilliseconds(ms));
        Assert.Equal(MachineState.Engaged, mbc.State);

        var rig = new Rig(mbc);
        rig.Run(TimeSpan.FromMilliseconds(5));

        Assert.Equal(MachineState.Parking, mbc.State);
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
