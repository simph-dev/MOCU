using System;


namespace Simph.Core.Motion
{
    /// <summary>
    /// A movement's profile up to a brake point, then a <see cref="BrakeCurve"/>
    /// to rest: the profile of a movement stopped before its end. Normalised to
    /// the braked movement, which is shorter and goes less far than the one it
    /// stops: a plan with this profile, the same start, the same T0 and the end
    /// point at <see cref="BrakeCurve.EndFraction"/> of the original way is, up to
    /// the brake point, the original plan itself (to rounding, about 1e-16).
    /// Compensated from T0 like any plan, it therefore gives the same commands as
    /// the original up to the frames that look past the brake point.
    /// </summary>
    public sealed class BrakedProfile : IMotionProfile
    {
        // The peaks are taken on a grid this fine in real time. A smooth peak
        // between two samples is missed by a share of about (step / its width)^2:
        // under 1e-6 for the lab's profiles of a second and longer.
        private const double PeakGridSeconds = 1e-4;

        private readonly IMotionProfile _original;
        private readonly BrakeCurve _brake;
        private readonly double _originalSeconds;
        private readonly double _brakeAtSeconds;
        private readonly double _totalSeconds;
        private readonly double _end;

        /// <param name="original">The profile of the movement under way.</param>
        /// <param name="originalDuration">That movement's duration.</param>
        /// <param name="brakeAt">The brake point, from the movement's T0.</param>
        /// <param name="brake">The brake from that point; it must not turn back.</param>
        public BrakedProfile(IMotionProfile original, TimeSpan originalDuration, TimeSpan brakeAt, BrakeCurve brake)
        {
            _original = original ?? throw new ArgumentNullException(nameof(original));
            _brake = brake ?? throw new ArgumentNullException(nameof(brake));

            if (originalDuration <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(originalDuration), originalDuration, "Duration must be positive.");
            if (brakeAt < TimeSpan.Zero || brakeAt >= originalDuration)
                throw new ArgumentOutOfRangeException(nameof(brakeAt), brakeAt, "The brake point must lie inside the movement.");
            if (brake.Reverses)
                throw new ArgumentException("A brake that turns back is not a profile: displacement must not decrease.", nameof(brake));
            if (!(brake.EndFraction > 0))
                throw new ArgumentException("A brake that ends where the movement began leaves nothing to normalise to.", nameof(brake));

            _originalSeconds = originalDuration.TotalSeconds;
            _brakeAtSeconds = brakeAt.TotalSeconds;
            _totalSeconds = _brakeAtSeconds + brake.Seconds;
            _end = brake.EndFraction;

            FindPeaks(out double peakVelocity, out double peakAcceleration);
            PeakVelocityFactor = peakVelocity;
            PeakAccelerationFactor = peakAcceleration;
        }

        public double PeakVelocityFactor { get; }
        public double PeakAccelerationFactor { get; }


        public double Displacement(double tau)
        {
            if (tau <= 0.0) return 0.0;
            if (tau >= 1.0) return 1.0;

            double t = tau * _totalSeconds;
            double fraction = t <= _brakeAtSeconds
                ? _original.Displacement(t / _originalSeconds)
                : _brake.Fraction(t - _brakeAtSeconds);

            return fraction / _end;
        }

        public double VelocityFactor(double tau)
        {
            if (tau < 0.0 || tau > 1.0) return 0.0;

            double t = tau * _totalSeconds;
            double perSecond = t <= _brakeAtSeconds
                ? _original.VelocityFactor(t / _originalSeconds) / _originalSeconds
                : _brake.Velocity(t - _brakeAtSeconds);

            return perSecond * _totalSeconds / _end;
        }

        public double AccelerationFactor(double tau)
        {
            if (tau < 0.0 || tau > 1.0) return 0.0;

            double t = tau * _totalSeconds;
            double perSecond2 = t <= _brakeAtSeconds
                ? _original.AccelerationFactor(t / _originalSeconds) / (_originalSeconds * _originalSeconds)
                : _brake.Acceleration(t - _brakeAtSeconds);

            return perSecond2 * _totalSeconds * _totalSeconds / _end;
        }


        /// <summary>
        /// The original's peaks may lie after the brake point and are then never
        /// reached, so they are looked for on the braked profile itself: sampled up
        /// to the brake point and over the brake, with the brake's own peak
        /// acceleration exact.
        /// </summary>
        private void FindPeaks(out double peakVelocity, out double peakAcceleration)
        {
            peakVelocity = 0.0;
            peakAcceleration = _brake.PeakAcceleration * _totalSeconds * _totalSeconds / _end;

            int samples = (int)Math.Ceiling(_totalSeconds / PeakGridSeconds);
            double brakePoint = _brakeAtSeconds / _totalSeconds;

            for (int i = 0; i <= samples + 1; i++)
            {
                // The last sample is the brake point itself, which the grid may step over.
                double tau = i <= samples ? (double)i / samples : brakePoint;

                peakVelocity = Math.Max(peakVelocity, VelocityFactor(tau));
                peakAcceleration = Math.Max(peakAcceleration, Math.Abs(AccelerationFactor(tau)));
            }
        }
    }
}
