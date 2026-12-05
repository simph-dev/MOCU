using System;
using System.IO;
using System.Text;

using Simph.Core.Geometry;
using Simph.Core.MotionProtocol;
using Simph.Core.Time;
using Simph.MotionLink;

namespace Simph.Core.Tests;

/// <summary>
/// The messages between Unity and the motion daemon as lines of JSON. Both sides
/// compile the same code, so a round trip here is a round trip between the processes.
/// </summary>
public class MessageJsonTests
{
    private static readonly Pose6 Away = new Pose6(roll: 0.01, pitch: -0.02, yaw: 0.03, surge: 0.125, sway: 0.0358, heave: -0.22);

    private static T RoundTrip<T>(T message) where T : Message
    {
        string line = MessageJson.Encode(message);
        Assert.DoesNotContain("\n", line);
        return Assert.IsType<T>(MessageJson.Decode(line));
    }

    [Fact]
    public void Requests_without_fields_survive_the_trip()
    {
        RoundTrip(new EngageRequest());
        RoundTrip(new ParkRequest());
        RoundTrip(new StopRequest());
        RoundTrip(new Heartbeat());
    }

    [Fact]
    public void Hello_carries_the_protocol_and_who_is_speaking()
    {
        var hello = RoundTrip(new HelloMessage(MessageJson.Protocol, "Unity", "0.2.0+abc"));
        Assert.Equal(MessageJson.Protocol, hello.Protocol);
        Assert.Equal("Unity", hello.Program);
        Assert.Equal("0.2.0+abc", hello.Build);

        var daemon = RoundTrip(new HelloMessage(MessageJson.Protocol, "Simph.Motion", "1.0", "simulated MBC"));
        Assert.Equal("simulated MBC", daemon.Machine);

        // The first builds of protocol 2 sent no "machine".
        var older = Assert.IsType<HelloMessage>(MessageJson.Decode("{\"type\":\"Hello\",\"protocol\":2,\"program\":\"Simph.Motion\",\"build\":\"1.0\"}"));
        Assert.Equal(string.Empty, older.Machine);
    }

    /// <summary>Exact to the tick and the nanosecond: Unity's TimeSpan.FromSeconds would round to milliseconds.</summary>
    [Fact]
    public void Prepare_and_Start_come_back_exact()
    {
        var prepare = RoundTrip(new PrepareRequest(7, Away, Pose6.Zero, TimeSpan.FromTicks(9_876_543), 3.5));
        Assert.Equal(7, prepare.MovementId);
        Assert.Equal(Away, prepare.From);
        Assert.Equal(Pose6.Zero, prepare.To);
        Assert.Equal(TimeSpan.FromTicks(9_876_543), prepare.Duration);
        Assert.Equal(3.5, prepare.ProfileSigmas);

        var start = RoundTrip(new StartRequest(7, new Timestamp(641_482_325_585_123)));
        Assert.Equal(641_482_325_585_123, start.T0.Nanoseconds);
    }

    [Fact]
    public void A_status_comes_back_whole()
    {
        var status = RoundTrip(new StatusReport(ServiceState.Moving, 3, Away, Away + Pose6.Translation(0.001, 0, 0), 1.25,
            4, 3, "movement 3 starts", new Timestamp(123_456_789_012), new LoopCounts(10, 1, 9, 42.5), "disk full"));

        Assert.Equal(ServiceState.Moving, status.State);
        Assert.Equal(3, status.MachineStateCode);
        Assert.Equal(Away, status.Pose);
        Assert.Equal(Away + Pose6.Translation(0.001, 0, 0), status.ReportedPose);
        Assert.Equal(1.25, status.ReplyAgeMilliseconds);
        Assert.Equal(4, status.PreparedMovementId);
        Assert.Equal(3, status.CurrentMovementId);
        Assert.Equal("movement 3 starts", status.Detail);
        Assert.Equal(123_456_789_012, status.At.Nanoseconds);
        Assert.Equal(10, status.Loop.SlotsSent);
        Assert.Equal(1, status.Loop.SlotsDropped);
        Assert.Equal(9, status.Loop.RepliesReceived);
        Assert.Equal(42.5, status.Loop.LateMaxMicroseconds);
        Assert.Equal("disk full", status.Problem);
    }

    /// <summary>JSON has no NaN or infinity; they go as null and come back as they were.</summary>
    [Fact]
    public void Values_not_measured_go_as_null()
    {
        var status = RoundTrip(new StatusReport(ServiceState.NoMachine, StatusReport.NoMachineState, Pose6.Zero, null,
            double.PositiveInfinity, 0, 0, "", default, default, ""));
        Assert.Null(status.ReportedPose);
        Assert.True(double.IsPositiveInfinity(status.ReplyAgeMilliseconds));

        var done = RoundTrip(new MovementDoneReport(2, false, double.NaN, 450, double.NaN, 0.1, double.NaN, 0.2));
        Assert.False(done.Completed);
        Assert.True(double.IsNaN(done.Platform10Milliseconds));
        Assert.Equal(450, done.Platform50Milliseconds);
        Assert.Contains("\"platform10Ms\":null", MessageJson.Encode(done));
    }

    [Fact]
    public void Replies_survive_the_trip()
    {
        Assert.Equal(5, RoundTrip(new PreparedReply(5)).MovementId);
        Assert.Equal(99, RoundTrip(new StartedReply(5, new Timestamp(99))).T0.Nanoseconds);

        var refused = RoundTrip(new RefusedReply(MessageType.Start, 5, "T0 is 3.0 ms ahead"));
        Assert.Equal(MessageType.Start, refused.Request);
        Assert.Equal("T0 is 3.0 ms ahead", refused.Reason);
    }

    [Theory]
    [InlineData("not json", "not a JSON object")]
    [InlineData("{\"type\":\"Dance\"}", "not a known MessageType")]
    [InlineData("{\"type\":\"Start\",\"t0Ns\":5}", "lacks \"movementId\"")]
    [InlineData("{\"type\":\"Start\",\"movementId\":\"one\",\"t0Ns\":5}", "\"movementId\" is not a whole number")]
    [InlineData("{\"type\":\"Prepared\",\"movementId\":1.5}", "\"movementId\" is not a whole number")]
    [InlineData("{\"type\":\"Prepare\",\"movementId\":0,\"from\":{},\"to\":{},\"durationSeconds\":1,\"profileSigmas\":3}", "lacks \"rollRad\"")]
    public void A_line_that_is_not_a_message_is_refused_with_the_reason(string line, string reason)
    {
        var error = Assert.Throws<FormatException>(() => MessageJson.Decode(line));
        Assert.Contains(reason, error.Message);
    }

    [Fact]
    public void A_prepare_with_an_impossible_id_is_refused()
    {
        string line = MessageJson.Encode(new PrepareRequest(1, Away, Away, TimeSpan.FromSeconds(1), 3)).Replace("\"movementId\":1", "\"movementId\":0");
        Assert.Throws<FormatException>(() => MessageJson.Decode(line));
    }


    // --------------------------------------------------------------- frames

    [Fact]
    public void Lines_are_read_back_however_the_bytes_arrive()
    {
        var stream = new MemoryStream();
        Frames.Write(stream, new Heartbeat());
        Frames.Write(stream, new PreparedReply(3));
        Frames.Write(stream, new StartedReply(3, new Timestamp(42)));

        var reader = new FrameReader(new TrickleStream(stream.ToArray(), chunk: 7));
        Assert.IsType<Heartbeat>(reader.Read());
        Assert.Equal(3, Assert.IsType<PreparedReply>(reader.Read()).MovementId);
        Assert.Equal(42, Assert.IsType<StartedReply>(reader.Read()).T0.Nanoseconds);
        Assert.Null(reader.Read());
    }

    [Fact]
    public void A_line_longer_than_the_limit_is_refused()
    {
        var bytes = Encoding.UTF8.GetBytes(new string('x', Frames.MaxLineBytes + 10));
        var reader = new FrameReader(new MemoryStream(bytes));
        Assert.Throws<FormatException>(() => reader.Read());
    }

    /// <summary>A stream that hands over a few bytes per read, as TCP may.</summary>
    private sealed class TrickleStream : MemoryStream
    {
        private readonly int _chunk;

        public TrickleStream(byte[] bytes, int chunk) : base(bytes) => _chunk = chunk;

        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, _chunk));
    }
}
