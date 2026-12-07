using Simph.Core.Geometry;

using Simph.Moog.Protocol;

namespace Simph.Motion
{
    /// <summary>What to send in one slot.</summary>
    public readonly struct SendStep
    {
        public SendStep(MotionCommand command, Pose6 pose)
        {
            Command = command;
            Pose = pose;
        }

        public MotionCommand Command { get; }
        public Pose6 Pose { get; }
    }
}
