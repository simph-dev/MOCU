using Simph.Core.Time;

namespace Simph.Motion
{
    /// <summary>A movement that has ended, for the check against the MBC's replies.</summary>
    public sealed class FinishedMovement
    {
        public FinishedMovement(PreparedMovement movement, Timestamp t0, Timestamp ended, bool began, bool completed)
        {
            Movement = movement;
            T0 = t0;
            Ended = ended;
            Began = began;
            Completed = completed;
        }

        public PreparedMovement Movement { get; }
        public Timestamp T0 { get; }
        public Timestamp Ended { get; }

        /// <summary>False when it was cancelled before T0: nothing of it was sent.</summary>
        public bool Began { get; }

        /// <summary>The whole table was sent.</summary>
        public bool Completed { get; }
    }
}
