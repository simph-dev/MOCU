using System;
using System.IO;
using System.Linq;
using System.Text;

using Simph.Core.Geometry;
using Simph.Core.Motion.Limits;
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

        var done = RoundTrip(new MovementDoneReport(2, false, false, Away, double.NaN, 450, double.NaN, 0.1, double.NaN, 0.2));
        Assert.False(done.Completed);
        Assert.True(double.IsNaN(done.Platform10Milliseconds));
        Assert.Equal(450, done.Platform50Milliseconds);
        Assert.Contains("\"platform10Ms\":null", MessageJson.Encode(done));
    }

    [Fact]
    public void Replies_survive_the_trip()
    {
        Assert.Equal(5, RoundTrip(new PreparedReply(5)).MovementId);
        Assert.Equal("[Warning] Surge: near the limit", RoundTrip(new PreparedReply(5, "[Warning] Surge: near the limit")).Warnings);
        Assert.Equal(99, RoundTrip(new StartedReply(5, new Timestamp(99))).T0.Nanoseconds);

        var refused = RoundTrip(new RefusedReply(MessageType.Start, 5, "T0 is 3.0 ms ahead"));
        Assert.Equal(MessageType.Start, refused.Request);
        Assert.Equal("T0 is 3.0 ms ahead", refused.Reason);
    }

    /// <summary>
    /// One of every message, for the test below. A new message type fails that test
    /// until it has a sample here, and with it a JSON form in MessageJson.
    /// </summary>
    private static Message[] OneOfEach() => new Message[]
    {
        new HelloMessage(MessageJson.Protocol, "Simph.Motion", "1.0", "simulated MBC", simulated: true),
        LabRig(),
        new EngageRequest(), new ParkRequest(), new StopRequest(), new Heartbeat(),
        new PrepareRequest(3, Away, Pose6.Zero, TimeSpan.FromSeconds(1.5), 3),
        new StartRequest(3, new Timestamp(123)),
        new StatusReport(ServiceState.Holding, 3, Away, null, 0.5, 0, 0, "engaged at neutral", new Timestamp(7),
            new LoopCounts(10, 0, 10, 12.5), ""),
        new PreparedReply(3, "[Warning] Surge: acceleration near the limit"), new StartedReply(3, new Timestamp(124)),
        new RefusedReply(MessageType.Start, 3, "not prepared"),
        new DroppedReply(3, "stopped"),
        new MovementDoneReport(3, false, true, Away, 287, 501, 714, 0.08, 0.04, 0.12)
    };

    private static RigReport LabRig() => new RigReport("Moog MB-E-6DOF/12/1000", LabSetup.Neutral, LabSetup.Envelope, LabSetup.Model,
        new[] { new RigCalibration("drive", "2026-11-25-drive", "1db8ab17"), new RigCalibration("legs", "2026-11-25-legs", "7ee36d03") },
        @"C:\motion-logs\2026-12-08_10-00-00", new Timestamp(123_456_789_012));

    /// <summary>
    /// Fable's S7: what the engine needs of the platform comes from the daemon's
    /// setup, every number as it was, the unchecked bounds still unchecked.
    /// </summary>
    [Fact]
    public void The_rig_reads_back_number_for_number()
    {
        var sent = LabRig();
        var back = RoundTrip(sent);

        Assert.Equal(sent.Name, back.Name);
        Assert.Equal(sent.Neutral, back.Neutral);
        Assert.Equal(sent.RunFolder, back.RunFolder);
        Assert.Equal(sent.Origin, back.Origin);
        Assert.Equal(new[] { "drive 2026-11-25-drive 1db8ab17", "legs 2026-11-25-legs 7ee36d03" },
            back.Calibrations.Select(c => $"{c.Kind} {c.Id} {c.ContentSha256}"));

        foreach (var axis in Axes.All)
        {
            Assert.Equal(sent.Envelope[axis].MinPosition, back.Envelope[axis].MinPosition);
            Assert.Equal(sent.Envelope[axis].MaxPosition, back.Envelope[axis].MaxPosition);
            Assert.Equal(sent.Envelope[axis].MaxSpeed, back.Envelope[axis].MaxSpeed);
            Assert.Equal(sent.Envelope[axis].MaxAcceleration, back.Envelope[axis].MaxAcceleration);
        }

        Assert.Equal(sent.Envelope.MaxDuration, back.Envelope.MaxDuration);
        Assert.Equal(sent.Envelope.Legs!.ShortestMetres, back.Envelope.Legs!.ShortestMetres);
        Assert.Equal(sent.Envelope.Legs.LongestMetres, back.Envelope.Legs.LongestMetres);

        Assert.Equal(sent.Model.FilterAcceleration, back.Model.FilterAcceleration);
        Assert.Equal(sent.Model.DriveLag, back.Model.DriveLag);
        Assert.Equal(sent.Model.DriveDirectShare, back.Model.DriveDirectShare);
        Assert.Equal(sent.Model.Frame, back.Model.Frame);

        // The geometry is rebuilt from its five numbers: the same legs come out.
        var pose = Away;
        Assert.Equal(sent.Model.LegGeometry.LegLengths(pose), back.Model.LegGeometry.LegLengths(pose));
        Assert.Equal(sent.Envelope.Legs.Geometry.LegLengths(pose), back.Envelope.Legs.Geometry.LegLengths(pose));

        // A bound the lab has not set goes as null and comes back unchecked.
        var open = new MotionEnvelope(
            roll: new AxisLimits(double.NegativeInfinity, double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity),
            pitch: LabSetup.Envelope[Axis.Pitch], yaw: LabSetup.Envelope[Axis.Yaw],
            surge: LabSetup.Envelope[Axis.Surge], sway: LabSetup.Envelope[Axis.Sway], heave: LabSetup.Envelope[Axis.Heave]);
        var openBack = RoundTrip(new RigReport("open", LabSetup.Neutral, open, LabSetup.Model,
            Array.Empty<RigCalibration>(), "", new Timestamp(0)));
        Assert.Equal(double.NegativeInfinity, openBack.Envelope[Axis.Roll].MinPosition);
        Assert.Equal(double.PositiveInfinity, openBack.Envelope[Axis.Roll].MaxAcceleration);
        Assert.Null(openBack.Envelope.Legs);
        Assert.Null(openBack.Envelope.MaxDuration);
    }

    /// <summary>The daemon's Hello says what it drives; a Hello of protocol 2, without the flag, reads as the platform.</summary>
    [Fact]
    public void Hello_says_whether_the_daemon_drives_the_simulated_MBC()
    {
        Assert.True(RoundTrip(new HelloMessage(MessageJson.Protocol, "Simph.Motion", "1.0", "simulated MBC", simulated: true)).Simulated);
        Assert.False(RoundTrip(new HelloMessage(MessageJson.Protocol, "Simph.Motion", "1.0", "Moog at 192.168.2.1")).Simulated);

        var old = (HelloMessage)MessageJson.Decode("{\"type\":\"Hello\",\"protocol\":2,\"program\":\"Simph.Motion\",\"build\":\"0.9\"}");
        Assert.Equal(2, old.Protocol);
        Assert.False(old.Simulated);
    }

    /// <summary>Fable's note: TimeSpan.FromSeconds rounds to the millisecond in Unity, and this does not.</summary>
    [Theory]
    [InlineData(1.0005, 10_005_000)]
    [InlineData(0.1074, 1_074_000)]
    [InlineData(-2.5, -25_000_000)]
    public void Durations_from_seconds_are_exact_to_the_tick(double seconds, long ticks)
    {
        Assert.Equal(ticks, Durations.FromSeconds(seconds).Ticks);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(1e300)]
    public void A_number_that_is_no_duration_is_refused(double seconds)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Durations.FromSeconds(seconds));
    }

    /// <summary>
    /// Fable's M3 (2026-12-07): a message without a JSON form threw on the event
    /// log's thread and ended the daemon with the platform up. Every message type
    /// there is has one, and it reads back as it was written.
    /// </summary>
    [Fact]
    public void Every_message_type_has_a_JSON_form_that_reads_back()
    {
        var samples = OneOfEach();
        var types = typeof(Message).Assembly.GetTypes()
            .Where(t => typeof(Message).IsAssignableFrom(t) && !t.IsAbstract)
            .ToList();

        Assert.NotEmpty(types);

        foreach (var type in types)
        {
            var sample = samples.FirstOrDefault(m => m.GetType() == type);
            Assert.True(sample != null, $"{type.Name} has no sample in OneOfEach: add one, and its JSON form in MessageJson");

            string line = MessageJson.Encode(sample!);
            var back = MessageJson.Decode(line);

            Assert.IsType(type, back);
            Assert.Equal(line, MessageJson.Encode(back));
        }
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
