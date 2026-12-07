using System;

using Simph.Core.Geometry;


namespace Simph.Core.Motion.Limits
{
    /// <summary>
    /// What a particular machine is allowed to do, per axis and, when known, per
    /// leg. A choice of the lab's, unlike Platform.PlatformModel, which describes
    /// what the machine does. The lab's own limits are in config/rig-setup.json.
    /// </summary>
    public sealed class MotionEnvelope
    {
        private readonly AxisLimits[] _limits = new AxisLimits[6];

        /// <param name="legs">How long each leg may be; null leaves the legs unchecked.</param>
        /// <param name="maxDuration">The longest movement; null leaves the duration unchecked.</param>
        public MotionEnvelope(
            AxisLimits roll, AxisLimits pitch, AxisLimits yaw,
            AxisLimits surge, AxisLimits sway, AxisLimits heave,
            LegLimits legs = null, TimeSpan? maxDuration = null)
        {
            if (maxDuration != null && maxDuration.Value <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(maxDuration), maxDuration, "The longest movement must be above zero.");

            Legs = legs;
            MaxDuration = maxDuration;
            _limits[(int)Axis.Roll] = roll;
            _limits[(int)Axis.Pitch] = pitch;
            _limits[(int)Axis.Yaw] = yaw;
            _limits[(int)Axis.Surge] = surge;
            _limits[(int)Axis.Sway] = sway;
            _limits[(int)Axis.Heave] = heave;
        }

        public AxisLimits this[Axis axis] => _limits[(int)axis];

        /// <summary>How long each leg may be, or null when not established.</summary>
        public LegLimits Legs { get; }

        /// <summary>
        /// The longest movement the lab allows, or null when not established. A
        /// movement is a table worked out, checked and held in memory whole before it
        /// starts, and Stop cannot cut it short in less than a second, so its length
        /// is a safety limit like any other (the developer's 15 s, 2026-12-07).
        /// </summary>
        public TimeSpan? MaxDuration { get; }
    }
}
