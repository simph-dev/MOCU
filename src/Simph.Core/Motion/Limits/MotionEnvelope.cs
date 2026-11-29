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
        public MotionEnvelope(
            AxisLimits roll, AxisLimits pitch, AxisLimits yaw,
            AxisLimits surge, AxisLimits sway, AxisLimits heave,
            LegLimits legs = null)
        {
            Legs = legs;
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
    }
}
