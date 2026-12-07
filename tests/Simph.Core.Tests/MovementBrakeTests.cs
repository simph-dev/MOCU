using System;

using Simph.Core.Geometry;
using Simph.Core.Motion;
using Simph.Core.MotionProtocol;
using Simph.Motion;

namespace Simph.Core.Tests;

/// <summary>
/// The brake of a movement under way (the developer's decision of 2026-12-07):
/// the curve itself, and the braked movement as the daemon prepares it.
/// </summary>
public class MovementBrakeTests
{
    private static readonly TimeSpan Frame = TimeSpan.FromMilliseconds(1);

    [Fact]
    public void A_brake_curve_meets_the_movement_where_it_begins_and_ends_at_rest()
    {
        var brake = new BrakeCurve(startFraction: 0.3, velocityPerSecond: 0.2, accelerationPerSecond2: -0.05, seconds: 1.5);

        Assert.Equal(0.3, brake.Fraction(0), 15);
        Assert.Equal(0.2, brake.Velocity(0), 15);
        Assert.Equal(-0.05, brake.Acceleration(0), 15);

        Assert.Equal(0.0, brake.Velocity(1.5), 15);
        Assert.Equal(0.0, brake.Acceleration(1.5), 15);
        Assert.Equal(0.3 + 0.2 * 1.5 / 2 - 0.05 * 1.5 * 1.5 / 12, brake.EndFraction, 15);
        Assert.Equal(brake.EndFraction, brake.Fraction(1.5), 15);
        Assert.Equal(brake.EndFraction, brake.Fraction(9.0), 15);
        Assert.False(brake.Reverses);
    }

    [Theory]
    [InlineData(0.2, -0.05, 1.5)]
    [InlineData(0.2, 0.3, 1.0)]
    [InlineData(0.0126, 0.005, 1.0)]
    [InlineData(0.1, -0.29, 1.0)]
    public void The_brake_s_peak_acceleration_is_the_largest_on_the_curve(double velocity, double acceleration, double seconds)
    {
        var brake = new BrakeCurve(0.1, velocity, acceleration, seconds);

        double sampled = 0;
        for (int i = 0; i <= 100_000; i++)
            sampled = Math.Max(sampled, Math.Abs(brake.Acceleration(seconds * i / 100_000)));

        Assert.Equal(sampled, brake.PeakAcceleration, 9);
    }

    /// <summary>The speed is (1 - s)^2 (V (1 + 2 s) + A s): it turns back exactly when 3 V + A is below zero.</summary>
    [Fact]
    public void A_brake_that_would_have_to_come_back_says_so()
    {
        Assert.True(new BrakeCurve(0.5, 0.2, -1.0, 1.0).Reverses);     // 3 V + A = 0.6 - 1.0
        Assert.False(new BrakeCurve(0.5, 0.2, -1.0, 0.5).Reverses);    // 0.3 - 0.25

        var turning = new BrakeCurve(0.5, 0.2, -1.0, 1.0);
        Assert.Contains(new[] { 0.5, 0.7, 0.9 }, s => turning.Velocity(s) < 0);
    }

    /// <summary>
    /// 13 cm at 16 deg over 15 s, stopped 5 s in: at 1.3 cm/s and 5 mm/s^2 there, the
    /// shortest brake, 1 s, keeps well within the return's 0.25 m/s^2. Every pose of
    /// the braked plan lies on the movement's line.
    /// </summary>
    [Fact]
    public void A_brake_stays_on_the_movement_s_line_within_the_return_s_limits_and_ends_at_rest()
    {
        var (movement, brake) = Braked(seconds: 15, brakeAtSeconds: 5);

        var plan = brake.Plan;
        Assert.Equal(TimeSpan.FromSeconds(6), plan.Duration);

        var way = movement.Plan.Displacement;
        double length = Math.Sqrt(way.Surge * way.Surge + way.Sway * way.Sway);
        double largestOffLine = 0, largestAcceleration = 0;

        Pose6 previous = plan.Evaluate(plan.T0 - Frame), here = plan.Evaluate(plan.T0);
        for (int k = 1; k <= 6000 + 10; k++)
        {
            var next = plan.Evaluate(plan.T0 + TimeSpan.FromTicks(Frame.Ticks * k));
            var along = here - plan.From;

            largestOffLine = Math.Max(largestOffLine, Math.Abs(along.Surge * way.Sway - along.Sway * way.Surge) / length);
            Assert.Equal(0.0, along.Heave, 12);

            var second = (next - here * 2.0 + previous) * (1.0 / (Frame.TotalSeconds * Frame.TotalSeconds));
            largestAcceleration = Math.Max(largestAcceleration, Math.Sqrt(second.Surge * second.Surge + second.Sway * second.Sway));

            previous = here;
            here = next;
        }

        Assert.True(largestOffLine < 1e-12, $"{largestOffLine:G3} m off the line");
        Assert.InRange(largestAcceleration, 0.01, new ReturnLimits().PeakAccelerationMps2);
        Assert.Equal(0.0, plan.Velocity(plan.End).Surge, 12);
        Assert.Equal(plan.To, brake.End);
    }

    /// <summary>
    /// The compensation looks two frames past each frame it works out, so the
    /// brake's table is the movement's own up to two frames before the brake point:
    /// the frames already sent are never contradicted.
    /// </summary>
    [Fact]
    public void Up_to_two_frames_before_the_brake_point_the_commands_are_the_movement_s_own()
    {
        var (movement, brake) = Braked(seconds: 15, brakeAtSeconds: 5);
        int brakeFrame = 5000;
        double largest = 0;

        for (int k = 0; k <= brakeFrame - 2; k++)
        {
            var difference = brake.Table[k] - movement.Table[k];
            foreach (var axis in Axes.All) largest = Math.Max(largest, Math.Abs(difference[axis]));
        }

        Assert.True(largest < 1e-12, $"the tables differ by {largest:G3} before the brake point");

        var after = brake.Table[brakeFrame + 100] - movement.Table[brakeFrame + 100];
        Assert.True(Math.Abs(after.Surge) > 1e-6, "the brake changed nothing after its point");
    }

    [Fact]
    public void Near_its_end_a_movement_finishes_rather_than_brakes()
    {
        var movement = Prepared(seconds: 1);

        Assert.Null(new MovementBrake(Preparer()).Prepare(movement, TimeSpan.FromMilliseconds(500), out string reason));
        Assert.Contains("finishing is sooner", reason);
    }

    /// <summary>
    /// 13 cm in 2 s peaks at 0.28 m/s^2, 667 ms in. Braked there, the brake would
    /// begin at the movement's own acceleration, above the return's 0.25: there is no
    /// gentle brake, so the movement finishes.
    /// </summary>
    [Fact]
    public void A_movement_accelerating_harder_than_the_return_allows_is_not_braked()
    {
        var movement = Prepared(seconds: 2);

        Assert.Null(new MovementBrake(Preparer()).Prepare(movement, TimeSpan.FromMilliseconds(667), out string reason));
        Assert.Contains("keeps within the return's limits", reason);
        Assert.Contains("0.28", reason);
    }

    private static MovementPreparer Preparer() => new MovementPreparer(LabSetup.Model, LabSetup.Envelope);

    private static PreparedMovement Prepared(double seconds)
    {
        var plan = LabSetup.Stimulus(LabSetup.WidestHeadingDegrees, TimeSpan.FromSeconds(seconds));
        var movement = Preparer().Prepare(PrepareRequest.For(1, plan), out string reason);
        Assert.True(movement != null, reason);
        return movement!;
    }

    private static (PreparedMovement movement, PreparedMovement brake) Braked(double seconds, double brakeAtSeconds)
    {
        var movement = Prepared(seconds);
        var brake = new MovementBrake(Preparer()).Prepare(movement, TimeSpan.FromSeconds(brakeAtSeconds), out string reason);
        Assert.True(brake != null, reason);
        Assert.Same(movement, brake!.Stops);
        return (movement, brake);
    }
}
