using System;

using Simph.Core.Geometry;

using Simph.Moog.Protocol;

namespace Simph.Motion
{
    /// <summary>What the MBC last said, as the loop sees it at one slot.</summary>
    public readonly struct MachineReading
    {
        public MachineReading(MachineState? state, Pose6? reportedPose, TimeSpan replyAge)
        {
            State = state;
            ReportedPose = reportedPose;
            ReplyAge = replyAge;
        }

        /// <summary>Null before the first reply.</summary>
        public MachineState? State { get; }


        /// <summary>The pose in the reply, when the reply carried one.</summary>
        public Pose6? ReportedPose { get; }

        /// <summary>How long ago the reply arrived; <see cref="TimeSpan.MaxValue"/> if none has.</summary>
        public TimeSpan ReplyAge { get; }

        public static MachineReading None => new MachineReading(null, null, TimeSpan.MaxValue);
    }
}
