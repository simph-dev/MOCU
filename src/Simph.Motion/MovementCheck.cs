using System;
using System.Collections.Generic;

using Simph.Core.Geometry;
using Simph.Core.MotionProtocol;
using Simph.Core.Platform;
using Simph.Core.Time;

using Simph.Moog;
using Simph.Moog.Protocol;

namespace Simph.Motion
{
    /// <summary>
    /// After every movement: what the platform did, from the pose in the MBC's
    /// replies, and how far that was from what the platform model predicted for
    /// the commands sent. A model that has drifted from the machine shows here
    /// first, movement by movement, without a calibration run.
    /// </summary>
    public static class MovementCheck
    {
        /// <summary>
        /// Replies this long after the table still belong to the movement, the drives'
        /// slow tail, unless the commands leave its end sooner (<see cref="HeldUntil"/>).
        /// </summary>
        public static readonly TimeSpan Tail = TimeSpan.FromMilliseconds(500);

        /// <summary>Commands of the start pose run through the model first, so it starts from rest there.</summary>
        private const int LeadInFrames = 500;

        /// <summary>Metres and radians: a command this close to the end pose still holds it.</summary>
        private const double HeldWithin = 1e-6;

        /// <summary>
        /// Until when the commands held the movement's end: the end of its tail, or
        /// sooner the first command that moved the platform elsewhere or parked it.
        /// On the platform (2026-12-10) a park after a brake began its return to
        /// neutral 40 ms after the brake's table ended; measured over the whole tail,
        /// the return's start made 3.74 mm of end error out of a brake that ended
        /// within 0.02 mm.
        /// </summary>
        public static Timestamp HeldUntil(FinishedMovement finished, IReadOnlyList<SentRecord> commands)
        {
            var until = finished.Ended + Tail;

            foreach (var command in commands)
            {
                if (command.Due <= finished.Ended || command.Due >= until) continue;

                if (command.Command == MotionCommand.Disengage || !Held(command.Pose, finished.EndPose))
                    until = command.Due;
            }

            return until;
        }

        /// <param name="heldUntil">From <see cref="HeldUntil"/>: replies after it belong to what came next.</param>
        public static MovementDoneReport Report(FinishedMovement finished, PlatformModel model,
            IReadOnlyList<PoseSample> replies, Timestamp heldUntil)
        {
            var movement = finished.Movement;

            if (!finished.Began)
                return NotMeasured(finished);

            var seconds = new List<double>();
            var poses = new List<Pose6>();

            foreach (var reply in replies)
            {
                if (reply.Received < finished.T0 || reply.Received > heldUntil) continue;

                seconds.Add((reply.Received - finished.T0).TotalSeconds);
                poses.Add(reply.Pose);
            }

            if (poses.Count < 100)
                return NotMeasured(finished);

            var measured = MovementReport.Measure($"movement {movement.Id}", movement.Plan, seconds, poses);

            return new MovementDoneReport(movement.Id, finished.Completed, finished.Stopped, finished.EndPose,
                measured.PlatformMilliseconds[1], measured.PlatformMilliseconds[2], measured.PlatformMilliseconds[3],
                measured.BendMillimetres, measured.EndErrorMillimetres,
                ModelRmsMillimetres(movement, model, seconds, poses));
        }

        /// <summary>Root mean square distance between the reported and the predicted position.</summary>
        private static double ModelRmsMillimetres(PreparedMovement movement, PlatformModel model,
            IReadOnlyList<double> seconds, IReadOnlyList<Pose6> poses)
        {
            double frameSeconds = model.Frame.TotalSeconds;
            int tailFrames = (int)Math.Ceiling(Tail.TotalSeconds / frameSeconds);

            var sent = new List<Pose6>(LeadInFrames + movement.Table.Count + tailFrames);
            for (int k = -LeadInFrames; k < movement.Table.Count + tailFrames; k++)
                sent.Add(movement.Table[k]);

            var predicted = new PlatformResponse(model).Predict(sent);

            double sum = 0;
            int count = 0;

            for (int i = 0; i < poses.Count; i++)
            {
                int k = LeadInFrames + (int)Math.Round(seconds[i] / frameSeconds);
                if (k >= predicted.Length) continue;

                var error = poses[i] - predicted[k];
                sum += error.Surge * error.Surge + error.Sway * error.Sway + error.Heave * error.Heave;
                count++;
            }

            return count == 0 ? double.NaN : 1000.0 * Math.Sqrt(sum / count);
        }

        private static bool Held(Pose6 commanded, Pose6 end)
        {
            foreach (var axis in Axes.All)
            {
                if (Math.Abs(commanded[axis] - end[axis]) > HeldWithin) return false;
            }

            return true;
        }

        private static MovementDoneReport NotMeasured(FinishedMovement finished) =>
            new MovementDoneReport(finished.Movement.Id, finished.Completed, finished.Stopped, finished.EndPose,
                double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN);
    }
}
