using Simph.Core.MotionProtocol;
using Simph.Core.Time;

namespace Simph.Motion
{
    /// <summary>
    /// The loop for the client's dashboard: slots sent since the daemon began, and
    /// the latest a command left after its slot over the last whole second. Touched
    /// by the loop thread only.
    /// </summary>
    public sealed class LoopCounter
    {
        private const long SecondNanoseconds = 1_000_000_000;

        private long _slotsSent;
        private long _secondStartedNanoseconds;
        private double _lateMaxThisSecondMicroseconds;
        private double _lateMaxLastSecondMicroseconds;

        /// <param name="due">The slot's time.</param>
        /// <param name="sent">When the packet left; null when it did not.</param>
        public void CountSlot(Timestamp due, Timestamp? sent)
        {
            // Seconds of the loop's own time, not of the status: the figure must not
            // depend on how often a status goes out or which of them the client sees.
            if (due.Nanoseconds - _secondStartedNanoseconds >= SecondNanoseconds)
            {
                _lateMaxLastSecondMicroseconds = _lateMaxThisSecondMicroseconds;
                _lateMaxThisSecondMicroseconds = 0;
                _secondStartedNanoseconds = due.Nanoseconds;
            }

            if (sent == null) return;

            _slotsSent++;
            double late = (sent.Value.Nanoseconds - due.Nanoseconds) / 1e3;
            if (late > _lateMaxThisSecondMicroseconds) _lateMaxThisSecondMicroseconds = late;
        }

        /// <param name="slotsDropped">The loop's count of dropped slots since it began.</param>
        /// <param name="replies">The link's count of replies since it began.</param>
        public LoopCounts Counts(long slotsDropped, long replies) =>
            new LoopCounts(_slotsSent, slotsDropped, replies, _lateMaxLastSecondMicroseconds);
    }
}
