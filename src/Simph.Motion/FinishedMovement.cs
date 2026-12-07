using Simph.Core.Geometry;
using Simph.Core.Time;

namespace Simph.Motion
{
    /// <summary>A movement that has ended, for the check against the MBC's replies.</summary>
    public sealed class FinishedMovement
    {
        public FinishedMovement(PreparedMovement movement, Timestamp t0, Timestamp ended, bool began, bool completed,
            Pose6 endPose)
        {
            Movement = movement;
            T0 = t0;
            Ended = ended;
            Began = began;
            Completed = completed;
            EndPose = endPose;
        }

        /// <summary>What was sent: for a stopped movement, its brake, whose plan and table end where it stopped.</summary>
        public PreparedMovement Movement { get; }

        public Timestamp T0 { get; }
        public Timestamp Ended { get; }

        /// <summary>False when it was cancelled before T0: nothing of it was sent.</summary>
        public bool Began { get; }

        /// <summary>The whole table of the movement as asked for was sent: not stopped, not cut short.</summary>
        public bool Completed { get; }

        /// <summary>It was braked to a stop before its end (on Stop, Park or a lost client).</summary>
        public bool Stopped => Movement.Stops != null;

        /// <summary>The pose last commanded for it: its end point, where the brake stopped it, or where it was cut short.</summary>
        public Pose6 EndPose { get; }
    }
}
