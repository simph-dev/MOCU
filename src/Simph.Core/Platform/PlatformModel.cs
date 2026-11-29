using System;

using Simph.Core.Geometry;


namespace Simph.Core.Platform
{
    /// <summary>
    /// What the Moog does to a command between our packet and the platform's
    /// movement, as measured: the MBC's trajectory filter, then the drives. This
    /// is a description of the machine, used to compensate for it; what the lab
    /// allows the platform to do is a separate thing, the MotionEnvelope.
    /// The core carries no machine of its own: the lab's comes from
    /// config/rig-setup.json and the calibrations it names.
    /// </summary>
    public sealed class PlatformModel
    {
        /// <param name="filterAcceleration">
        /// ACC_LIM of the MBC's DOF trajectory filter on each axis. Has to match
        /// the MBC's configuration exactly, or the compensation is wrong.
        /// </param>
        /// <param name="driveLag">Time constant of the drives' first-order lag. Zero leaves the drives uncompensated.</param>
        /// <param name="driveDirectShare">
        /// The share of a command that reaches a leg at once, 0 to below 1. Zero is
        /// a pure first-order lag; see <see cref="DriveDirectShare"/>.
        /// </param>
        /// <param name="legGeometry">
        /// Where the legs are. The drive lag acts on each leg's length, where the
        /// drives really work: compensated per axis instead, the platform rose
        /// 0.45-0.55 mm on a fast diagonal movement (2026-11-24).
        /// </param>
        /// <param name="frame">One MBC frame, 1 ms.</param>
        public PlatformModel(Pose6 filterAcceleration, TimeSpan driveLag, double driveDirectShare, HexapodGeometry legGeometry, TimeSpan frame)
        {
            if (driveLag < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(driveLag), driveLag, "Cannot be negative.");
            if (!(driveDirectShare >= 0 && driveDirectShare < 1))
                throw new ArgumentOutOfRangeException(nameof(driveDirectShare), driveDirectShare, "Must be from 0 to below 1.");
            if (frame <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(frame), frame, "Must be positive.");

            foreach (var axis in Axes.All)
                if (!(filterAcceleration[axis] > 0))
                    throw new ArgumentOutOfRangeException(nameof(filterAcceleration), filterAcceleration, $"{axis} must be positive.");

            FilterAcceleration = filterAcceleration;
            DriveLag = driveLag;
            DriveDirectShare = driveDirectShare;
            LegGeometry = legGeometry ?? throw new ArgumentNullException(nameof(legGeometry));
            Frame = frame;
        }

        public Pose6 FilterAcceleration { get; }
        public TimeSpan DriveLag { get; }

        /// <summary>
        /// The share of a leg's command that shows up at once; the rest follows
        /// the first-order lag <see cref="DriveLag"/>:
        /// (1 + share lag s) / (1 + lag s). A pure lag with the same mean delay
        /// puts the middle of a movement on time but not its end, which on the
        /// lab's platform arrived 40 ms late. The lab's values, how they were
        /// fitted and what they leave unexplained are in its calibration file,
        /// config/calibrations/*-drive.json.
        /// </summary>
        public double DriveDirectShare { get; }

        public HexapodGeometry LegGeometry { get; }
        public TimeSpan Frame { get; }
    }
}
