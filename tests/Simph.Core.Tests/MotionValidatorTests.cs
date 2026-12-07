using System;
using System.Linq;

using Simph.Core.Geometry;
using Simph.Core.Motion;
using Simph.Core.Motion.Compensation;
using Simph.Core.Motion.Limits;
using Simph.Core.Time;

using Xunit;

namespace Simph.Core.Tests;

public class MotionValidatorTests
{
    private static MotionValidator Validator() => new MotionValidator(LabSetup.Envelope);

    private static ValidationIssue? IssueFor(ValidationResult result, Axis axis, string check) =>
        result.Issues.SingleOrDefault(i => i.Axis == axis && i.Check == check);


    /// <summary>
    /// The stimulus as the papers describe it, commanded at its own duration,
    /// sits at a little over half the platform's acceleration ceiling. Nothing to
    /// report.
    /// </summary>
    [Fact]
    public void Accepts_the_stimulus_at_its_intended_duration_without_complaint()
    {
        var result = Validator().Validate(LabSetup.Intended());

        Assert.True(result.Accepted);
        Assert.False(result.HasWarnings, result.Describe());
    }

    [Fact]
    public void The_intended_stimulus_uses_about_half_the_acceleration_available()
    {
        var plan = LabSetup.Intended();
        double fraction = plan.PeakAcceleration.Surge / LabSetup.Envelope[Axis.Surge].MaxAcceleration;

        Assert.InRange(fraction, 0.50, 0.60);
    }

    /// <summary>
    /// Commanding the movement at 0.8 of its duration puts the surge axis at about
    /// 85% of the MBC's 2.0 m/s^2 trajectory-filter limit. The movement is still
    /// legal, so it is not refused, only flagged.
    /// </summary>
    [Fact]
    public void Warns_that_the_compensated_command_comes_close_to_the_filter_limit_on_surge()
    {
        var result = Validator().Validate(LabSetup.Commanded());

        Assert.True(result.Accepted, "still within the limit, so not refused");

        var issue = IssueFor(result, Axis.Surge, "acceleration");
        Assert.NotNull(issue);
        Assert.Equal(IssueSeverity.Warning, issue.Severity);
        Assert.InRange(issue.Value / issue.Limit, 0.82, 0.90);
    }

    /// <summary>
    /// At the widest heading surge carries 0.125 m of the 0.13 m, sway only
    /// 0.036 m, so sway asks for a quarter of the acceleration.
    /// </summary>
    [Fact]
    public void Says_nothing_about_sway_which_has_room_to_spare()
    {
        var result = Validator().Validate(LabSetup.Commanded());

        Assert.Null(IssueFor(result, Axis.Sway, "acceleration"));

        var plan = LabSetup.Commanded();
        double fraction = plan.PeakAcceleration.Sway / LabSetup.Envelope[Axis.Sway].MaxAcceleration;
        Assert.InRange(fraction, 0.20, 0.30);
    }

    /// <summary>
    /// Straight ahead there is no heading offset, so surge carries the whole
    /// 0.13 m and is the worst case. Even then the compensated command stays
    /// under the limit - only just.
    /// </summary>
    [Fact]
    public void Still_fits_straight_ahead_where_surge_carries_everything()
    {
        var result = Validator().Validate(LabSetup.Commanded(headingDegrees: 0));

        Assert.True(result.Accepted, result.Describe());
        Assert.InRange(LabSetup.Commanded(0).PeakAcceleration.Surge, 1.75, 1.80);
    }

    /// <summary>
    /// Compensating any harder does not fit. At 0.7 the surge acceleration passes
    /// 2.0 m/s^2 and the plan has to be refused rather than silently reshaped by
    /// the filter.
    /// </summary>
    [Fact]
    public void Refuses_a_command_compressed_far_enough_to_pass_the_limit()
    {
        var plan = LabSetup.Stimulus(headingDegrees: 0,
            commandedDuration: LabSetup.StimulusDuration * 0.7);

        var result = Validator().Validate(plan);

        Assert.False(result.Accepted);
        Assert.Contains(result.Rejections, i => i.Axis == Axis.Surge && i.Check == "acceleration");
    }

    [Fact]
    public void Refuses_coordinates_that_are_not_numbers()
    {
        var plan = new MotionPlan(
            LabSetup.Neutral,
            Pose6.Translation(double.NaN, 0, -0.22),
            LabSetup.StimulusDuration, Timestamp.Zero, LabSetup.Profile());

        var result = Validator().Validate(plan);

        Assert.False(result.Accepted);
        Assert.Contains(result.Rejections, i => i.Check == "finite");
    }

    [Fact]
    public void Refuses_an_end_point_outside_the_travel_limits()
    {
        var plan = new MotionPlan(
            LabSetup.Neutral,
            Pose6.Translation(surge: 0.40, sway: 0, heave: -0.22),
            TimeSpan.FromSeconds(4), Timestamp.Zero, LabSetup.Profile());

        var result = Validator().Validate(plan);

        Assert.False(result.Accepted);

        var issue = result.Rejections.Single(i => i.Axis == Axis.Surge && i.Check == "position");
        Assert.Equal(0.259, issue.Limit, 3);
    }

    /// <summary>
    /// Heave is deliberately left unbounded in the envelope: the experiments park
    /// at -0.22 m while the data sheet gives +/- 0.178 m, so the two are measured
    /// from different origins and the offset is not recorded anywhere readable.
    /// Until it is established, the neutral pose must not be refused.
    /// </summary>
    [Fact]
    public void Does_not_refuse_the_neutral_pose_it_actually_parks_at()
    {
        var result = Validator().Validate(LabSetup.Intended());

        Assert.DoesNotContain(result.Issues, i => i.Axis == Axis.Heave && i.Check == "position");
    }

    /// <summary>
    /// With the profile rescaled, the step at the start is small enough that the
    /// platform absorbs it within a couple of milliseconds, so there is nothing
    /// to report. The check still exists to catch a profile that starts further
    /// from rest - which is exactly what the old endpoint clamping produced.
    /// </summary>
    [Fact]
    public void Says_nothing_about_the_start_of_a_rescaled_profile()
    {
        var result = Validator().Validate(LabSetup.Commanded());

        Assert.DoesNotContain(result.Issues, i => i.Check == "onset");
    }

    [Fact]
    public void Warns_when_a_movement_starts_too_far_from_rest()
    {
        // A single sigma keeps so little of the bell that the curve begins at 61%
        // of its peak speed - an extreme stand-in for any profile that does not
        // ease in.
        var plan = new MotionPlan(
            LabSetup.Neutral,
            LabSetup.Neutral + Pose6.Translation(0.13, 0, 0),
            LabSetup.StimulusDuration, Timestamp.Zero, new GaussianCdfProfile(1.0));

        var result = Validator().Validate(plan);
        var issue = IssueFor(result, Axis.Surge, "onset");

        Assert.NotNull(issue);
        Assert.Equal(IssueSeverity.Warning, issue.Severity);
    }

    [Fact]
    public void Reports_every_problem_at_once_rather_than_the_first()
    {
        var plan = new MotionPlan(
            LabSetup.Neutral,
            Pose6.Translation(surge: 0.40, sway: 0.40, heave: -0.22),
            TimeSpan.FromMilliseconds(400), Timestamp.Zero, LabSetup.Profile());

        var result = Validator().Validate(plan);

        Assert.False(result.Accepted);
        Assert.True(result.Rejections.Count() >= 4, result.Describe());
    }


    // ------------------------------------------------- what is actually sent

    [Fact]
    public void Accepts_the_compensated_stimulus_at_its_intended_duration()
    {
        var result = Validator().Validate(LabSetup.Compensated(LabSetup.Intended()));

        Assert.True(result.Accepted, result.Describe());
    }

    /// <summary>
    /// The live experiments shorten the command to 0.8 s. That plan passes on its
    /// own, at 1.77 m/s^2, but its compensated command asks the filter for 2.70:
    /// compensation belongs on the honest 1 s duration, not on top of the factor.
    /// </summary>
    [Fact]
    public void Refuses_to_compensate_a_movement_whose_plan_alone_would_pass()
    {
        var plan = LabSetup.Commanded(headingDegrees: 0);

        Assert.True(Validator().Validate(plan).Accepted);

        var result = Validator().Validate(LabSetup.Compensated(plan));
        var issue = IssueFor(result, Axis.Surge, "filter acceleration");

        Assert.False(result.Accepted);
        Assert.NotNull(issue);
        Assert.Equal(IssueSeverity.Rejected, issue.Severity);
    }

    /// <summary>
    /// The command overshoots the end point by about 2 mm, so a plan that
    /// stops exactly at the travel limit sends a command past it.
    /// </summary>
    [Fact]
    public void Refuses_a_command_that_overshoots_the_travel_limit()
    {
        double limit = LabSetup.Envelope[Axis.Surge].MaxPosition;
        var plan = new MotionPlan(
            Pose6.Translation(surge: limit - LabSetup.Distance, sway: 0, heave: -0.22),
            Pose6.Translation(surge: limit, sway: 0, heave: -0.22),
            LabSetup.StimulusDuration, Timestamp.Zero, LabSetup.Profile());

        Assert.True(Validator().Validate(plan).Accepted);

        var result = Validator().Validate(LabSetup.Compensated(plan));
        var issue = IssueFor(result, Axis.Surge, "command position");

        Assert.False(result.Accepted);
        Assert.NotNull(issue);
    }

    [Fact]
    public void A_compensated_movement_still_gets_the_plan_checks()
    {
        var plan = LabSetup.Stimulus(0, TimeSpan.FromMilliseconds(300));

        var result = Validator().Validate(LabSetup.Compensated(plan));

        Assert.NotNull(IssueFor(result, Axis.Surge, "acceleration"));
        Assert.NotNull(IssueFor(result, Axis.Surge, "filter acceleration"));
    }

    /// <summary>The frames of the standard stimulus with one of them changed.</summary>
    private static CommandTable Tampered(int frame, Func<Pose6, Pose6> change)
    {
        var table = LabSetup.Compensated(LabSetup.Intended());
        var frames = new Pose6[table.Count];
        for (int k = 0; k < frames.Length; k++) frames[k] = table[k];

        frames[frame] = change(frames[frame]);
        return new CommandTable(table.Motion, frames);
    }

    /// <summary>
    /// What the command did when it was worked out between frames: one frame near
    /// the end jumping millimetres. The filter would have smoothed it, but a
    /// command that jumps is broken, and it is refused before it is sent.
    /// </summary>
    [Fact]
    public void Refuses_a_command_that_jumps_between_frames()
    {
        var result = Validator().Validate(Tampered(998, pose => pose + Pose6.Translation(0.005, 0, 0)));

        Assert.False(result.Accepted);
        Assert.NotNull(IssueFor(result, Axis.Surge, "command step"));
    }

    /// <summary>
    /// Forward and low, each axis inside its own limit, but together they ask the
    /// front legs for about 0.43 m of stroke where they have 0.32. The MBC would
    /// clamp them and bend the movement without saying so.
    /// </summary>
    [Fact]
    public void Refuses_a_pose_the_legs_cannot_reach_though_each_axis_is_within_its_limit()
    {
        var plan = new MotionPlan(LabSetup.Neutral, Pose6.Translation(surge: 0.25, sway: 0, heave: -0.39),
            TimeSpan.FromSeconds(4), Timestamp.Zero, LabSetup.Profile());

        var result = Validator().Validate(plan);

        Assert.DoesNotContain(result.Issues, issue => issue.Check == "position");
        Assert.Contains(result.Rejections, issue => issue.Check == "leg length");
    }

    [Fact]
    public void The_standard_stimulus_keeps_every_leg_within_its_stroke()
    {
        var result = Validator().Validate(LabSetup.Compensated(LabSetup.Intended()));

        Assert.DoesNotContain(result.Issues, issue => issue.Check == "leg length");
    }

    [Fact]
    public void Checks_the_legs_on_every_frame_of_the_command()
    {
        var result = Validator().Validate(Tampered(500, pose => pose.With(Axis.Heave, -0.45)));

        Assert.Contains(result.Rejections, issue => issue.Check == "leg length" && issue.Message.Contains("command"));
    }

    [Fact]
    public void Refuses_a_command_with_one_frame_that_is_not_a_number()
    {
        var result = Validator().Validate(Tampered(500, pose => pose.With(Axis.Pitch, double.NaN)));

        Assert.False(result.Accepted);
        Assert.Contains(result.Rejections, issue => issue.Check == "finite");
    }

    [Fact]
    public void A_compensated_movement_with_coordinates_that_are_not_numbers_is_refused_once()
    {
        var plan = new MotionPlan(LabSetup.Neutral,
            Pose6.Translation(surge: double.NaN, sway: 0, heave: -0.22),
            LabSetup.StimulusDuration, Timestamp.Zero, LabSetup.Profile());

        var result = Validator().Validate(LabSetup.Compensated(plan));

        Assert.False(result.Accepted);
        Assert.Single(result.Rejections);
    }


    // ------------------------------------------------- the lab's own limits

    /// <summary>
    /// Fable's M2 (2026-12-07): "1000" typed for "1.0" was a movement of 16 minutes,
    /// prepared at the cost of hundreds of megabytes and stopped by nothing but the
    /// emergency stop. The longest is now the lab's 15 s, refused on its own and at once.
    /// </summary>
    [Fact]
    public void A_movement_longer_than_the_lab_allows_is_refused_and_nothing_else_is_checked()
    {
        var hour = new MotionPlan(LabSetup.Neutral, LabSetup.Neutral + Pose6.Translation(0.13, 0, 0),
            TimeSpan.FromSeconds(1000), Timestamp.Zero, LabSetup.Profile());

        var started = DateTime.UtcNow;
        var result = Validator().Validate(hour);

        var issue = Assert.Single(result.Issues);
        Assert.False(result.Accepted);
        Assert.Equal("duration", issue.Check);
        Assert.Contains("longer than the 15 s allowed", issue.Message);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(1), "the plan was sampled before it was refused");

        var fifteen = new MotionPlan(LabSetup.Neutral, LabSetup.Neutral + Pose6.Translation(0.13, 0, 0),
            TimeSpan.FromSeconds(15), Timestamp.Zero, LabSetup.Profile());
        Assert.True(Validator().Validate(fifteen).Accepted);
    }

    /// <summary>
    /// Fable's S12: against a negative limit every value is within it, so a sign
    /// typed by mistake into the rig setup switched the check off without a word.
    /// </summary>
    [Theory]
    [InlineData(-0.5, 2.0, -0.2, 0.2)]
    [InlineData(0.5, -2.0, -0.2, 0.2)]
    [InlineData(0.0, 2.0, -0.2, 0.2)]
    [InlineData(double.NaN, 2.0, -0.2, 0.2)]
    [InlineData(0.5, 2.0, 0.2, -0.2)]
    [InlineData(0.5, 2.0, 0.2, 0.2)]
    public void Limits_that_make_no_sense_are_refused(double speed, double acceleration, double min, double max)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new AxisLimits(min, max, speed, acceleration));
    }

    [Fact]
    public void A_bound_not_established_is_still_allowed()
    {
        var open = new AxisLimits(double.NegativeInfinity, double.PositiveInfinity, double.PositiveInfinity, 2.0);
        Assert.False(open.PositionKnown);
    }
}
