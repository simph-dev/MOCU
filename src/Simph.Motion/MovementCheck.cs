using System;
using System.Collections.Generic;

using Simph.Core.Geometry;
using Simph.Core.MotionProtocol;
using Simph.Core.Platform;
using Simph.Core.Time;

using Simph.Moog;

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


    /// <summary>
    /// After every movement: what the platform did, from the pose in the MBC's
    /// replies, and how far that was from what the platform model predicted for
    /// the commands sent. A model that has drifted from the machine shows here
    /// first, movement by movement, without a calibration run.
    /// </summary>
    public static class MovementCheck
    {
        /// <summary>Replies this long after the table still belong to the movement: the drives' slow tail.</summary>
        public static readonly TimeSpan Tail = TimeSpan.FromMilliseconds(500);

        /// <summary>Commands of the start pose run through the model first, so it starts from rest there.</summary>
        private const int LeadInFrames = 500;

        public static MovementDoneReport Report(FinishedMovement finished, PlatformModel model,
            IReadOnlyList<PoseSample> replies)
        {
            var movement = finished.Movement;

            if (!finished.Began)
                return NotMeasured(movement.Id);

            var seconds = new List<double>();
            var poses = new List<Pose6>();
            var end = finished.Ended + Tail;

            foreach (var reply in replies)
            {
                if (reply.Received < finished.T0 || reply.Received > end) continue;

                seconds.Add((reply.Received - finished.T0).TotalSeconds);
                poses.Add(reply.Pose);
            }

            if (poses.Count < 100)
                return NotMeasured(movement.Id, finished.Completed);

            var measured = MovementReport.Measure($"movement {movement.Id}", movement.Plan, seconds, poses);

            return new MovementDoneReport(movement.Id, finished.Completed,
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

        private static MovementDoneReport NotMeasured(int id, bool completed = false) =>
            new MovementDoneReport(id, completed, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN);
    }
}
