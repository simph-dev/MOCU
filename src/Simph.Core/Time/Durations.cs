using System;

namespace Simph.Core.Time
{
    /// <summary>Durations from numbers, the same in Unity as in .NET.</summary>
    public static class Durations
    {
        /// <summary>
        /// Exact to the tick (100 ns). TimeSpan.FromSeconds rounds to the millisecond
        /// on the .NET Framework API profile Unity compiles against, and to the tick
        /// on .NET: the same line would give a movement of 1.0005 s in one and 1.001 s
        /// in the other. Code that Unity compiles uses this instead.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">Not a finite number, or beyond what a TimeSpan holds.</exception>
        public static TimeSpan FromSeconds(double seconds)
        {
            double ticks = Math.Round(seconds * TimeSpan.TicksPerSecond);

            // Written as !(...) so that NaN is refused too.
            if (!(ticks >= TimeSpan.MinValue.Ticks && ticks <= TimeSpan.MaxValue.Ticks))
                throw new ArgumentOutOfRangeException(nameof(seconds), seconds, "Not a duration a TimeSpan can hold.");

            return TimeSpan.FromTicks((long)ticks);
        }
    }
}
