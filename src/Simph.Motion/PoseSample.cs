using Simph.Core.Geometry;
using Simph.Core.Time;

namespace Simph.Motion
{
    /// <summary>One pose the MBC reported, with when it arrived.</summary>
    public readonly struct PoseSample
    {
        public PoseSample(Timestamp received, Pose6 pose)
        {
            Received = received;
            Pose = pose;
        }

        public Timestamp Received { get; }
        public Pose6 Pose { get; }
    }
}
