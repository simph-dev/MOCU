using System;

using Simph.Core.Geometry;
using Simph.Core.Motion;
using Simph.Core.Time;

namespace Simph.Motion
{
    /// <summary>
    /// How gentle the daemon's own return to neutral is. The defaults are the
    /// daemon's first choice, not Adam's: a fifth of the peak acceleration of the
    /// lab's 13 cm, 1 s stimulus (1.1 m/s^2), so that a return a participant did
    /// not expect is not mistaken for one.
    /// </summary>
    public sealed class ReturnLimits
    {
        public ReturnLimits(TimeSpan? minimumDuration = null, double peakAccelerationMps2 = 0.25,
            double peakAngularAccelerationDegPerS2 = 15.0, double profileSigmas = 3.0)
        {
            if (!(peakAccelerationMps2 > 0)) throw new ArgumentOutOfRangeException(nameof(peakAccelerationMps2));
            if (!(peakAngularAccelerationDegPerS2 > 0)) throw new ArgumentOutOfRangeException(nameof(peakAngularAccelerationDegPerS2));

            MinimumDuration = minimumDuration ?? TimeSpan.FromSeconds(2);
            PeakAccelerationMps2 = peakAccelerationMps2;
            PeakAngularAccelerationDegPerS2 = peakAngularAccelerationDegPerS2;
            ProfileSigmas = profileSigmas;
        }

        public TimeSpan MinimumDuration { get; }
        public double PeakAccelerationMps2 { get; }
        public double PeakAngularAccelerationDegPerS2 { get; }

        /// <summary>The width of the Gaussian velocity profile, as in the stimuli.</summary>
        public double ProfileSigmas { get; }
    }


    /// <summary>
    /// The movement the daemon makes by itself to bring the platform back to
    /// neutral before it parks. Left to itself, the MBC parks from wherever the
    /// platform is by sending each leg to its neutral length on its own: from
    /// 13 cm on 2026-11-30 the legs arrived one after another over 2.6 s, in the
    /// order of their distance, and the platform turned by up to 1.5 deg of yaw
    /// on the way though nothing asked it to turn. The return here is a straight
    /// line, compensated and checked frame by frame like any client movement.
    /// </summary>
    public sealed class ReturnToNeutral
    {
        /// <summary>The return is not a client's movement; it reports as movement 0.</summary>
        public const int MovementId = 0;

        private readonly Pose6 _neutral;
        private readonly MovementPreparer _preparer;
        private readonly ReturnLimits _limits;

        public ReturnToNeutral(Pose6 neutral, MovementPreparer preparer, ReturnLimits? limits = null)
        {
            _neutral = neutral;
            _preparer = preparer ?? throw new ArgumentNullException(nameof(preparer));
            _limits = limits ?? new ReturnLimits();
        }

        /// <returns>The return from <paramref name="from"/>, or null with <paramref name="reason"/> saying why not.</returns>
        public PreparedMovement? Prepare(Pose6 from, out string reason)
        {
            var profile = new GaussianCdfProfile(_limits.ProfileSigmas);
            var duration = Duration(from, _neutral, profile, _limits);
            var plan = new MotionPlan(from, _neutral, duration, Timestamp.Zero, profile);

            return _preparer.Prepare(MovementId, plan, out reason);
        }

        /// <summary>
        /// The shortest duration, in whole milliseconds and at least the minimum,
        /// at which neither the translation nor any rotation exceeds its peak
        /// acceleration. Every axis follows the same profile, so the peak of each
        /// is the profile's peak factor times its distance over the duration squared.
        /// </summary>
        public static TimeSpan Duration(Pose6 from, Pose6 to, IMotionProfile profile, ReturnLimits limits)
        {
            var way = to - from;
            double distanceM = Math.Sqrt(way.Surge * way.Surge + way.Sway * way.Sway + way.Heave * way.Heave);
            double turnRad = Math.Max(Math.Abs(way.Roll), Math.Max(Math.Abs(way.Pitch), Math.Abs(way.Yaw)));
            double angularLimitRadPerS2 = limits.PeakAngularAccelerationDegPerS2 * Math.PI / 180.0;

            double seconds = Math.Max(limits.MinimumDuration.TotalSeconds, Math.Max(
                Math.Sqrt(profile.PeakAccelerationFactor * distanceM / limits.PeakAccelerationMps2),
                Math.Sqrt(profile.PeakAccelerationFactor * turnRad / angularLimitRadPerS2)));

            return TimeSpan.FromMilliseconds(Math.Ceiling(seconds * 1000.0));
        }
    }
}
