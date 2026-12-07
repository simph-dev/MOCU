using System;

using Simph.Core.Geometry;
using Simph.Core.Motion;
using Simph.Core.Motion.Compensation;
using Simph.Core.Motion.Limits;
using Simph.Core.Platform;
using Simph.Core.Time;

namespace Simph.Core.Tests;

/// <summary>
/// The numbers the lab actually runs with, so the tests below read as statements
/// about the real experiment rather than about invented values.
///
/// Taken from MirrorExperiment/Parameters.cs on branch MirrorExperiments, and
/// from the published heading-discrimination method (Yakubovich et al. 2020:
/// 0.13 m in 1 s, peak velocity 0.31 m/s, peak acceleration 1.14 m/s^2).
/// </summary>
public static class LabSetup
{
    /// <summary>Parameters.Distance - metres travelled in one stimulus.</summary>
    public const double Distance = 0.13;

    /// <summary>Parameters.StimulusDuration - what the participant should experience.</summary>
    public static readonly TimeSpan StimulusDuration = TimeSpan.FromSeconds(1);

    /// <summary>Parameters.ProfileSigmas.</summary>
    public const double Sigmas = 3.0;

    /// <summary>
    /// Parameters.MoogMovementDurationCorrectionFactor. The commanded duration is
    /// the intended one multiplied by this, because the platform takes longer to
    /// travel than it is told to.
    /// </summary>
    public const double CorrectionFactor = 0.8;

    /// <summary>Parameters.StartHeading - the widest heading offset, in degrees.</summary>
    public const double WidestHeadingDegrees = 16.0;

    /// <summary>Parameters.MoogNeutralPosition.</summary>
    public static readonly Pose6 Neutral = Pose6.Translation(surge: 0, sway: 0, heave: -0.22);

    /// <summary>MachineSettings.DesiredFPS of 1000 - one position per millisecond.</summary>
    public static readonly TimeSpan CommandInterval = TimeSpan.FromMilliseconds(1);


    // The lab's platform, written out here rather than read from config/: the
    // tests below are about the filter, the compensation and the validator, and
    // should not change when a new calibration or limit is committed. These are
    // the values of config/rig-setup.json and its calibrations as of 2026-11-26;
    // RigSetupTests read the real files.

    /// <summary>The MBC's geometry.xml.</summary>
    public static readonly HexapodGeometry Geometry = new HexapodGeometry(0.7874, 0.1016, 0.5715, 0.1016, 0.47752);

    /// <summary>ACC_LIM of the MBC's DOF trajectory filter (motionbase.xml).</summary>
    public static readonly Pose6 FilterAcceleration =
        new Pose6(roll: 1.75, pitch: 1.75, yaw: 1.75, surge: 2.0, sway: 2.0, heave: 2.0);

    /// <summary>The trajectory filter, and the drives as calibration 2026-11-25-drive describes them.</summary>
    public static readonly PlatformModel Model = new PlatformModel(
        FilterAcceleration, TimeSpan.FromMilliseconds(107.4), 0.092, Geometry, TimeSpan.FromMilliseconds(1));

    private const double Deg = Math.PI / 180.0;

    /// <summary>
    /// The lab's safety limits: positions and speeds from the data sheet,
    /// accelerations at ACC_LIM, heave +/-0.178 m about neutral, and each leg
    /// within the MBC's command stroke (0.02032-0.32004 m) beyond the retracted
    /// length of calibration 2026-11-25-legs (0.71863 m); movements of 15 s at most.
    /// </summary>
    public static readonly MotionEnvelope Envelope = new MotionEnvelope(
        roll:  new AxisLimits(-21 * Deg, 21 * Deg, 30 * Deg, 1.75),
        pitch: new AxisLimits(-22 * Deg, 22 * Deg, 30 * Deg, 1.75),
        yaw:   new AxisLimits(-22 * Deg, 22 * Deg, 40 * Deg, 1.75),
        surge: new AxisLimits(-0.241, 0.259, 0.5, 2.0),
        sway:  new AxisLimits(-0.259, 0.259, 0.5, 2.0),
        heave: new AxisLimits(-0.398, -0.042, 0.3, 2.0),
        legs: new LegLimits(Geometry, 0.71863 + 0.02032, 0.71863 + 0.32004),
        maxDuration: TimeSpan.FromSeconds(15));


    public static GaussianCdfProfile Profile() => new GaussianCdfProfile(Sigmas);

    /// <summary>
    /// The stimulus movement: forward along a heading <paramref name="headingDegrees"/>
    /// off straight ahead, starting from the neutral pose.
    /// </summary>
    public static MotionPlan Stimulus(double headingDegrees, TimeSpan commandedDuration)
    {
        double heading = headingDegrees * Math.PI / 180.0;

        var displacement = Pose6.Translation(
            surge: Distance * Math.Cos(heading),
            sway: Distance * Math.Sin(heading),
            heave: 0);

        return new MotionPlan(Neutral, Neutral + displacement, commandedDuration, Timestamp.Zero, Profile());
    }

    /// <summary>The movement as the participant should experience it.</summary>
    public static MotionPlan Intended(double headingDegrees = WidestHeadingDegrees) =>
        Stimulus(headingDegrees, StimulusDuration);

    /// <summary>The movement as the live experiments command it, shortened by the correction factor.</summary>
    public static MotionPlan Commanded(double headingDegrees = WidestHeadingDegrees) =>
        Stimulus(headingDegrees, StimulusDuration * CorrectionFactor);

    /// <summary>The plan with the filter and the drives compensated, frame by frame as the new system sends it.</summary>
    public static CommandTable Compensated(MotionPlan plan) =>
        new CompensatedMotion(plan, Model).Table();

    /// <summary>
    /// What the send loop puts out at each instant on the frame grid: the
    /// command table, the start point before it and its last frame after it.
    /// The simulations take the command this way.
    /// </summary>
    public static Func<Timestamp, Pose6> Streamed(CompensatedMotion motion)
    {
        var table = motion.Table();
        long frameTicks = table.Frame.Ticks;

        return now => table[(int)Math.Round((double)(now - motion.Plan.T0).Ticks / frameTicks)];
    }
}
