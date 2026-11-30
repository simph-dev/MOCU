using System;

using Simph.Core.Geometry;
using Simph.Core.Motion;
using Simph.Core.Time;

namespace Simph.Core.MotionProtocol
{
    /// <summary>
    /// What the motion daemon is doing, as it tells its client. The buttons of
    /// the control panel follow it: each value says which requests it accepts.
    /// </summary>
    public enum ServiceState : byte
    {
        /// <summary>No reply from the MBC. Nothing is accepted.</summary>
        NoMachine = 0,

        /// <summary>Parked with the motors off. Engage is accepted.</summary>
        Ready = 1,

        /// <summary>
        /// Rising to neutral, 12-12.7 s on this machine, the first 7 s without moving.
        /// Park is accepted and obeyed at once (measured 2026-11-29).
        /// </summary>
        Engaging = 2,

        /// <summary>Engaged and holding a pose. Prepare, Start, Stop and Park are accepted.</summary>
        Holding = 3,

        /// <summary>
        /// A movement is started or under way. Stop and Park let it finish first;
        /// Prepare for the next one is accepted.
        /// </summary>
        Moving = 4,

        /// <summary>Going home. Nothing is accepted until Ready.</summary>
        Parking = 5,

        /// <summary>The MBC reports a fault and parks by itself. Nothing is accepted until Ready.</summary>
        Fault = 6
    }


    /// <summary>Which message a frame carries. Requests go to the daemon, the rest come from it.</summary>
    public enum MessageType : ushort
    {
        Engage = 1,
        Park = 2,
        Prepare = 3,
        Start = 4,
        Stop = 5,
        Heartbeat = 6,

        Status = 101,
        Prepared = 102,
        Started = 103,
        Refused = 104,
        MovementDone = 105
    }


    /// <summary>One message between the motion daemon and its client.</summary>
    public abstract class Message
    {
        public abstract MessageType Type { get; }
    }


    // ------------------------------------------------------------------ requests

    /// <summary>Rise to neutral. Accepted in Ready only.</summary>
    public sealed class EngageRequest : Message
    {
        public override MessageType Type => MessageType.Engage;
    }

    /// <summary>Go home. A movement under way finishes first.</summary>
    public sealed class ParkRequest : Message
    {
        public override MessageType Type => MessageType.Park;
    }

    /// <summary>
    /// Stop moving: a movement under way finishes and the platform holds where it
    /// ended; a started movement whose T0 has not come is cancelled, and so is a
    /// prepared one.
    /// </summary>
    public sealed class StopRequest : Message
    {
        public override MessageType Type => MessageType.Stop;
    }

    /// <summary>
    /// Sent by the client every 100 ms. When none has come for 0.5 s the daemon
    /// treats the client as lost.
    /// </summary>
    public sealed class Heartbeat : Message
    {
        public override MessageType Type => MessageType.Heartbeat;
    }

    /// <summary>
    /// First step of a movement: the daemon compensates and checks it now, while
    /// the trial is being set up, so a movement it cannot do is refused before
    /// anyone presses the button. Answered with Prepared or Refused.
    /// </summary>
    public sealed class PrepareRequest : Message
    {
        public PrepareRequest(int movementId, Pose6 from, Pose6 to, TimeSpan duration, double profileSigmas)
        {
            if (movementId <= 0)
                throw new ArgumentOutOfRangeException(nameof(movementId), movementId, "Movement ids start at 1.");

            MovementId = movementId;
            From = from;
            To = to;
            Duration = duration;
            ProfileSigmas = profileSigmas;
        }

        /// <summary>Chosen by the client, greater than zero; names the movement in every later message.</summary>
        public int MovementId { get; }

        public Pose6 From { get; }
        public Pose6 To { get; }
        public TimeSpan Duration { get; }

        /// <summary>The Gaussian CDF profile's width, the only profile there is.</summary>
        public double ProfileSigmas { get; }

        public override MessageType Type => MessageType.Prepare;

        /// <summary>The movement as a plan; its T0 comes later, with Start.</summary>
        public MotionPlan ToPlan() =>
            new MotionPlan(From, To, Duration, Timestamp.Zero, new GaussianCdfProfile(ProfileSigmas));

        public static PrepareRequest For(int movementId, MotionPlan plan)
        {
            if (!(plan.Profile is GaussianCdfProfile profile))
                throw new ArgumentException("Only the Gaussian CDF profile can be sent to the daemon.", nameof(plan));

            return new PrepareRequest(movementId, plan.From, plan.To, plan.Duration, profile.Sigmas);
        }
    }

    /// <summary>
    /// Second step: begin the prepared movement at <see cref="T0"/>, on the clock
    /// both processes share. The daemon moves T0 up to its own 1 ms grid and
    /// answers Started with the T0 it will use, or Refused.
    /// </summary>
    public sealed class StartRequest : Message
    {
        public StartRequest(int movementId, Timestamp t0)
        {
            MovementId = movementId;
            T0 = t0;
        }

        public int MovementId { get; }
        public Timestamp T0 { get; }

        public override MessageType Type => MessageType.Start;
    }


    // ------------------------------------------------------------------- replies

    /// <summary>
    /// The daemon's state, sent on every change and every 100 ms, so it doubles as
    /// the daemon's heartbeat.
    /// </summary>
    public sealed class StatusReport : Message
    {
        /// <summary>For <see cref="MachineStateCode"/> before the MBC has replied.</summary>
        public const byte NoMachineState = 0xFF;

        public StatusReport(ServiceState state, byte machineStateCode, Pose6 pose,
            int preparedMovementId, int currentMovementId, string detail)
        {
            State = state;
            MachineStateCode = machineStateCode;
            Pose = pose;
            PreparedMovementId = preparedMovementId;
            CurrentMovementId = currentMovementId;
            Detail = detail ?? string.Empty;
        }

        public ServiceState State { get; }

        /// <summary>The MBC's own state, CDS7330 4.3.1, for display; <see cref="NoMachineState"/> if none.</summary>
        public byte MachineStateCode { get; }

        /// <summary>The pose being commanded now.</summary>
        public Pose6 Pose { get; }

        /// <summary>The movement prepared and waiting for Start, or 0.</summary>
        public int PreparedMovementId { get; }

        /// <summary>The movement started or under way, or 0.</summary>
        public int CurrentMovementId { get; }

        /// <summary>Why the state is what it is, in words, such as "client lost; parking in 7 s".</summary>
        public string Detail { get; }

        public override MessageType Type => MessageType.Status;
    }

    /// <summary>The movement was compensated and checked and waits for Start.</summary>
    public sealed class PreparedReply : Message
    {
        public PreparedReply(int movementId) => MovementId = movementId;

        public int MovementId { get; }

        public override MessageType Type => MessageType.Prepared;
    }

    /// <summary>The movement will begin at <see cref="T0"/>, on the daemon's 1 ms grid.</summary>
    public sealed class StartedReply : Message
    {
        public StartedReply(int movementId, Timestamp t0)
        {
            MovementId = movementId;
            T0 = t0;
        }

        public int MovementId { get; }
        public Timestamp T0 { get; }

        public override MessageType Type => MessageType.Started;
    }

    /// <summary>A request was not carried out, and why.</summary>
    public sealed class RefusedReply : Message
    {
        public RefusedReply(MessageType request, int movementId, string reason)
        {
            Request = request;
            MovementId = movementId;
            Reason = reason ?? string.Empty;
        }

        public MessageType Request { get; }

        /// <summary>The movement the request named, or 0.</summary>
        public int MovementId { get; }

        public string Reason { get; }

        public override MessageType Type => MessageType.Refused;
    }

    /// <summary>
    /// A movement is over, with what the platform did, measured from the pose in
    /// the MBC's replies: when it covered 10, 50 and 90% of the way (from T0, to
    /// set against the plan's own), how far it strayed from the straight line,
    /// how far from the end point it settled, and how far the reported pose was
    /// from the platform model's prediction for what was sent.
    /// </summary>
    public sealed class MovementDoneReport : Message
    {
        public MovementDoneReport(int movementId, bool completed,
            double platform10Milliseconds, double platform50Milliseconds, double platform90Milliseconds,
            double bendMillimetres, double endErrorMillimetres, double modelRmsMillimetres)
        {
            MovementId = movementId;
            Completed = completed;
            Platform10Milliseconds = platform10Milliseconds;
            Platform50Milliseconds = platform50Milliseconds;
            Platform90Milliseconds = platform90Milliseconds;
            BendMillimetres = bendMillimetres;
            EndErrorMillimetres = endErrorMillimetres;
            ModelRmsMillimetres = modelRmsMillimetres;
        }

        public int MovementId { get; }

        /// <summary>False when the movement was cut short by a fault or a lost MBC.</summary>
        public bool Completed { get; }

        public double Platform10Milliseconds { get; }
        public double Platform50Milliseconds { get; }
        public double Platform90Milliseconds { get; }
        public double BendMillimetres { get; }
        public double EndErrorMillimetres { get; }

        /// <summary>Root mean square distance between the reported and the predicted position.</summary>
        public double ModelRmsMillimetres { get; }

        public override MessageType Type => MessageType.MovementDone;
    }
}
