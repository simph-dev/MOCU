using System;

using Simph.Core.Geometry;
using Simph.Core.Motion;

namespace Simph.Motion
{
    /// <summary>
    /// Stops a movement under way before its end, smoothly: on Stop, on Park and
    /// when the client is lost (the developer's decision of 2026-12-07; until
    /// then a movement always finished). From a brake point a little ahead, the
    /// platform follows a <see cref="BrakeCurve"/> to rest on the movement's own
    /// line, compensated and checked frame by frame like any movement.
    ///
    /// The brake takes the shortest time between <see cref="Shortest"/> and
    /// <see cref="Longest"/>, in whole milliseconds, whose acceleration stays
    /// within the return to neutral's limits (<see cref="ReturnLimits"/>): the
    /// gentlest motion the daemon makes on its own. There is no brake, and the
    /// movement finishes as it would have, when finishing ends sooner, when no
    /// such time keeps within the limits (a movement accelerating harder than
    /// they allow at the brake point), or when the brake would turn back.
    /// </summary>
    public sealed class MovementBrake
    {
        public static readonly TimeSpan Shortest = TimeSpan.FromSeconds(1);
        public static readonly TimeSpan Longest = TimeSpan.FromSeconds(3);

        private readonly MovementPreparer _preparer;
        private readonly ReturnLimits _limits;

        public MovementBrake(MovementPreparer preparer, ReturnLimits? limits = null)
        {
            _preparer = preparer ?? throw new ArgumentNullException(nameof(preparer));
            _limits = limits ?? new ReturnLimits();
        }

        /// <param name="movement">The movement under way.</param>
        /// <param name="brakeAt">The brake point, from the movement's T0, on the frame grid.</param>
        /// <returns>
        /// The braked movement, with the same id and T0 and <see cref="PreparedMovement.Stops"/>
        /// set; or null, with <paramref name="reason"/> saying why the movement finishes instead.
        /// </returns>
        public PreparedMovement? Prepare(PreparedMovement movement, TimeSpan brakeAt, out string reason)
        {
            if (movement == null) throw new ArgumentNullException(nameof(movement));

            var plan = movement.Plan;

            if (brakeAt <= TimeSpan.Zero || brakeAt >= plan.Duration)
            {
                reason = $"the movement ends at {plan.Duration.TotalSeconds:F3} s, before a brake could begin at {brakeAt.TotalSeconds:F3} s";
                return null;
            }

            // Asked first, with the shortest brake: near its end a movement is best
            // left to finish, whatever else a brake there would run into.
            if (brakeAt + Shortest >= plan.Duration)
            {
                reason = FinishingIsSooner(plan, brakeAt, brakeAt + Shortest);
                return null;
            }

            var brake = ShortestWithinLimits(plan, brakeAt, out reason);
            if (brake == null) return null;

            var stopsAt = brakeAt + TimeSpan.FromMilliseconds(Math.Round(brake.Seconds * 1000.0));

            if (stopsAt >= plan.Duration)
            {
                reason = FinishingIsSooner(plan, brakeAt, stopsAt);
                return null;
            }

            if (brake.EndFraction > 1.0)
            {
                // Not seen with the Gaussian profile; a guard for others.
                reason = $"the brake would carry the platform past the movement's end ({brake.EndFraction:F4} of its way)";
                return null;
            }

            var profile = new BrakedProfile(plan.Profile, plan.Duration, brakeAt, brake);
            var braked = new MotionPlan(plan.From, Pose6.Lerp(plan.From, plan.To, brake.EndFraction), stopsAt, plan.T0, profile);

            var prepared = _preparer.Prepare(movement.Id, braked, out reason);
            if (prepared == null) return null;

            reason = string.Empty;
            return new PreparedMovement(prepared.Id, prepared.Plan, prepared.Table, prepared.Warnings, stops: movement);
        }

        private static string FinishingIsSooner(MotionPlan plan, TimeSpan brakeAt, TimeSpan stopsAt) =>
            $"finishing is sooner: the movement ends at {plan.Duration.TotalSeconds:F3} s, " +
            $"a brake from {brakeAt.TotalSeconds:F3} s would end at {stopsAt.TotalSeconds:F3} s";

        /// <summary>
        /// The shortest brake in whole milliseconds that neither turns back nor
        /// accelerates past the limits; the axes share the brake's shape, so each is
        /// its distance times the brake's peak. Two thousand tries of a few
        /// operations each: no cleverness needed.
        /// </summary>
        private BrakeCurve? ShortestWithinLimits(MotionPlan plan, TimeSpan brakeAt, out string reason)
        {
            double seconds = plan.Duration.TotalSeconds;
            double tau = brakeAt.TotalSeconds / seconds;

            double fraction = plan.Profile.Displacement(tau);
            double velocity = plan.Profile.VelocityFactor(tau) / seconds;
            double acceleration = plan.Profile.AccelerationFactor(tau) / (seconds * seconds);

            var way = plan.Displacement;
            double distanceM = Math.Sqrt(way.Surge * way.Surge + way.Sway * way.Sway + way.Heave * way.Heave);
            double turnRad = Math.Max(Math.Abs(way.Roll), Math.Max(Math.Abs(way.Pitch), Math.Abs(way.Yaw)));
            double angularLimitRadPerS2 = _limits.PeakAngularAccelerationDegPerS2 * Math.PI / 180.0;

            bool turnedBack = false;

            for (long ms = (long)Shortest.TotalMilliseconds; ms <= (long)Longest.TotalMilliseconds; ms++)
            {
                var brake = new BrakeCurve(fraction, velocity, acceleration, ms / 1000.0);

                if (brake.Reverses)
                {
                    turnedBack = true;
                    continue;
                }

                double peak = brake.PeakAcceleration;
                if (peak * distanceM <= _limits.PeakAccelerationMps2 && peak * turnRad <= angularLimitRadPerS2)
                {
                    reason = string.Empty;
                    return brake;
                }
            }

            reason = turnedBack
                ? "no brake of 1-3 s both stops without turning back and keeps within the return's limits"
                : $"no brake of 1-3 s keeps within the return's limits ({_limits.PeakAccelerationMps2} m/s^2, " +
                  $"{_limits.PeakAngularAccelerationDegPerS2} deg/s^2); at the brake point the movement itself " +
                  $"accelerates at {Math.Abs(acceleration) * distanceM:F3} m/s^2 and " +
                  $"{Math.Abs(acceleration) * turnRad * 180.0 / Math.PI:F2} deg/s^2";
            return null;
        }
    }
}
