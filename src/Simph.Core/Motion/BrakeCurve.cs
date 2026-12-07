using System;


namespace Simph.Core.Motion
{
    /// <summary>
    /// How a movement under way is brought to rest: from the fraction of its way,
    /// the speed and the acceleration it has at the brake point, a quartic in
    /// normalised time s = t / duration that ends with zero speed and zero
    /// acceleration. With V = speed x duration and A = acceleration x duration^2
    /// (both in fractions of the way),
    /// x(s) = x0 + V s + A s^2 / 2 + c3 s^3 + c4 s^4, c3 = -(V + 2 A / 3), c4 = (V + A / 2) / 2,
    /// which matches position, speed and acceleration at s = 0, so the command
    /// has no step and no jump in acceleration where the brake begins.
    ///
    /// <para>Everything is in fractions of the movement's way, as in
    /// <see cref="IMotionProfile"/>: every axis of a movement follows one
    /// profile along one straight line, so a brake worked out on the fraction
    /// keeps the platform on that line. Multiply by an axis's distance for
    /// metres or radians.</para>
    /// </summary>
    public sealed class BrakeCurve
    {
        private readonly double _start;
        private readonly double _v;
        private readonly double _a;
        private readonly double _c3;
        private readonly double _c4;

        /// <param name="startFraction">How far along its way the movement is at the brake point.</param>
        /// <param name="velocityPerSecond">Its speed there, in fractions of the way per second.</param>
        /// <param name="accelerationPerSecond2">Its acceleration there, in fractions of the way per second squared.</param>
        /// <param name="seconds">How long the brake takes.</param>
        public BrakeCurve(double startFraction, double velocityPerSecond, double accelerationPerSecond2, double seconds)
        {
            if (!(seconds > 0) || double.IsInfinity(seconds))
                throw new ArgumentOutOfRangeException(nameof(seconds), seconds, "A brake takes a finite, positive time.");

            Seconds = seconds;
            _start = startFraction;
            _v = velocityPerSecond * seconds;
            _a = accelerationPerSecond2 * seconds * seconds;
            _c3 = -(_v + 2.0 * _a / 3.0);
            _c4 = (_v + _a / 2.0) / 2.0;

            EndFraction = _start + _v / 2.0 + _a / 12.0;
        }

        public double Seconds { get; }

        /// <summary>Where the brake leaves the platform, as a fraction of the movement's way.</summary>
        public double EndFraction { get; }

        /// <summary>
        /// True when the brake would turn back on the way. Its speed is
        /// (1 - s)^2 (V (1 + 2 s) + A s), linear inside the brackets, so it stays
        /// at or above zero over the whole brake exactly when V and 3 V + A do. A
        /// movement slowing down hard is stopped sooner than a long brake would
        /// let it, and a long brake would have to come back.
        /// </summary>
        public bool Reverses => _v < 0 || 3.0 * _v + _a < 0;

        /// <summary>
        /// The largest magnitude of the brake's acceleration, in fractions of the
        /// way per second squared. Its acceleration is a quadratic in s, so the
        /// largest is at s = 0 (the movement's own), at s = 1 (zero) or at the
        /// vertex.
        /// </summary>
        public double PeakAcceleration
        {
            get
            {
                double peak = Math.Abs(_a);

                if (_c4 != 0)
                {
                    double vertex = -_c3 / (4.0 * _c4);
                    if (vertex > 0 && vertex < 1) peak = Math.Max(peak, Math.Abs(AccelerationAt(vertex)));
                }

                return peak / (Seconds * Seconds);
            }
        }

        /// <summary>The fraction of the way at <paramref name="secondsIn"/> after the brake point; held at the end after it.</summary>
        public double Fraction(double secondsIn)
        {
            double s = Clamp(secondsIn / Seconds);
            return _start + s * (_v + s * (_a / 2.0 + s * (_c3 + s * _c4)));
        }

        /// <summary>Speed in fractions of the way per second; zero after the brake.</summary>
        public double Velocity(double secondsIn)
        {
            double s = secondsIn / Seconds;
            if (s < 0 || s > 1) return 0.0;

            return (_v + s * (_a + s * (3.0 * _c3 + s * 4.0 * _c4))) / Seconds;
        }

        /// <summary>Acceleration in fractions of the way per second squared; zero after the brake.</summary>
        public double Acceleration(double secondsIn)
        {
            double s = secondsIn / Seconds;
            if (s < 0 || s > 1) return 0.0;

            return AccelerationAt(s) / (Seconds * Seconds);
        }

        private double AccelerationAt(double s) => _a + s * (6.0 * _c3 + s * 12.0 * _c4);

        private static double Clamp(double s) => s < 0 ? 0 : s > 1 ? 1 : s;
    }
}
