using System;

using Simph.Core.Geometry;

using Simph.Moog.Protocol;

namespace Simph.Motion
{
    /// <summary>What the MBC last said, as the loop sees it at one slot.</summary>
    public readonly struct MachineReading
    {
        public MachineReading(MachineState? state, bool faultWordsClear, Pose6? reportedPose, TimeSpan replyAge)
        {
            State = state;
            FaultWordsClear = faultWordsClear;
            ReportedPose = reportedPose;
            ReplyAge = replyAge;
        }

        /// <summary>Null before the first reply.</summary>
        public MachineState? State { get; }

        /// <summary>All three latched fault words are zero.</summary>
        public bool FaultWordsClear { get; }

        /// <summary>The pose in the reply, when the reply carried one.</summary>
        public Pose6? ReportedPose { get; }

        /// <summary>How long ago the reply arrived; <see cref="TimeSpan.MaxValue"/> if none has.</summary>
        public TimeSpan ReplyAge { get; }

        public static MachineReading None => new MachineReading(null, true, null, TimeSpan.MaxValue);
    }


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
