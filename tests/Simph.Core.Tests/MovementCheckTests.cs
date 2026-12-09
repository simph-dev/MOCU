using Simph.Core.Geometry;
using Simph.Core.MotionProtocol;
using Simph.Core.Time;
using Simph.Moog;
using Simph.Moog.Protocol;
using Simph.Motion;

namespace Simph.Core.Tests;

/// <summary>Where the check of a movement stops: at the end of its tail, or where the commands left its end.</summary>
public class MovementCheckTests
{
    private static readonly Timestamp Ended = new Timestamp(10_000_000_000);

    private static FinishedMovement Finished()
    {
        var movement = new MovementPreparer(LabSetup.Model, LabSetup.Envelope)
            .Prepare(PrepareRequest.For(1, LabSetup.Intended()), out _)!;

        return new FinishedMovement(movement, Ended - TimeSpan.FromSeconds(1), Ended, began: true, completed: true,
            movement.End);
    }

    /// <summary>The end pose held for the whole tail, then <paramref name="after"/> from the given millisecond on.</summary>
    private static List<SentRecord> Commands(Pose6 end, int fromMilliseconds, Pose6 after, MotionCommand command)
    {
        var sent = new List<SentRecord>();

        for (int ms = 1; ms <= 600; ms++)
        {
            bool held = ms < fromMilliseconds;
            var due = Ended + TimeSpan.FromMilliseconds(ms);
            sent.Add(new SentRecord(ms, (uint)ms, due, due, held ? end : after, held ? MotionCommand.Null : command, false));
        }

        return sent;
    }

    [Fact]
    public void The_check_takes_the_whole_tail_while_the_end_is_held()
    {
        var finished = Finished();
        var sent = Commands(finished.EndPose, int.MaxValue, finished.EndPose, MotionCommand.Null);

        Assert.Equal(Ended + MovementCheck.Tail, MovementCheck.HeldUntil(finished, sent));
    }

    [Fact]
    public void The_check_stops_where_the_next_table_leaves_the_end()
    {
        var finished = Finished();
        var elsewhere = finished.EndPose + Pose6.Translation(0.0001, 0, 0);
        var sent = Commands(finished.EndPose, 40, elsewhere, MotionCommand.Null);

        Assert.Equal(Ended + TimeSpan.FromMilliseconds(40), MovementCheck.HeldUntil(finished, sent));
    }

    /// <summary>The pose stays, but the MBC takes the platform down from it.</summary>
    [Fact]
    public void The_check_stops_at_a_disengage()
    {
        var finished = Finished();
        var sent = Commands(finished.EndPose, 25, finished.EndPose, MotionCommand.Disengage);

        Assert.Equal(Ended + TimeSpan.FromMilliseconds(25), MovementCheck.HeldUntil(finished, sent));
    }

    /// <summary>Below a micrometre: rounding in a table, not a movement.</summary>
    [Fact]
    public void A_command_within_a_micrometre_of_the_end_still_holds_it()
    {
        var finished = Finished();
        var sent = Commands(finished.EndPose, 40, finished.EndPose + Pose6.Translation(1e-9, 0, 0), MotionCommand.Null);

        Assert.Equal(Ended + MovementCheck.Tail, MovementCheck.HeldUntil(finished, sent));
    }
}
