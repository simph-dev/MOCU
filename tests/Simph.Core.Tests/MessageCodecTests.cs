using System;

using Simph.Core.Geometry;
using Simph.Core.MotionProtocol;
using Simph.Core.Time;

namespace Simph.Core.Tests;

/// <summary>
/// The frames between Unity and the motion daemon. Each side compiles the same
/// codec, so a round trip here is a round trip between the two processes.
/// </summary>
public class MessageCodecTests
{
    private static readonly Pose6 Away = new Pose6(roll: 0.01, pitch: -0.02, yaw: 0.03, surge: 0.125, sway: 0.0358, heave: -0.22);

    private static T RoundTrip<T>(T message) where T : Message
    {
        var frame = MessageCodec.Encode(message);
        int length = MessageCodec.ReadBodyLength(frame);

        Assert.Equal(frame.Length - MessageCodec.LengthPrefixBytes, length);

        var decoded = MessageCodec.Decode(frame.AsSpan(MessageCodec.LengthPrefixBytes));
        return Assert.IsType<T>(decoded);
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
    public void A_prepared_movement_arrives_as_the_same_plan()
    {
        var plan = LabSetup.Intended(16.0);

        var request = RoundTrip(PrepareRequest.For(7, plan));
        var arrived = request.ToPlan();

        Assert.Equal(7, request.MovementId);
        Assert.Equal(plan.From, arrived.From);
        Assert.Equal(plan.To, arrived.To);
        Assert.Equal(plan.Duration, arrived.Duration);
        Assert.Equal(LabSetup.Sigmas, request.ProfileSigmas);
    }

    [Fact]
    public void Times_and_poses_are_exact()
    {
        var t0 = new Timestamp(123_456_789_012_345);

        Assert.Equal(t0, RoundTrip(new StartRequest(3, t0)).T0);
        Assert.Equal(t0, RoundTrip(new StartedReply(3, t0)).T0);

        var status = RoundTrip(new StatusReport(ServiceState.Holding, 3, Away, 4, 3, "client lost; parking in 7 s"));

        Assert.Equal(ServiceState.Holding, status.State);
        Assert.Equal(3, status.MachineStateCode);
        Assert.Equal(Away, status.Pose);
        Assert.Equal(4, status.PreparedMovementId);
        Assert.Equal(3, status.CurrentMovementId);
        Assert.Equal("client lost; parking in 7 s", status.Detail);
    }

    [Fact]
    public void A_refusal_carries_its_reason_in_any_language()
    {
        var refused = RoundTrip(new RefusedReply(MessageType.Start, 9, "T0 уже прошёл"));

        Assert.Equal(MessageType.Start, refused.Request);
        Assert.Equal(9, refused.MovementId);
        Assert.Equal("T0 уже прошёл", refused.Reason);
    }

    [Fact]
    public void A_movement_report_keeps_every_number()
    {
        var done = RoundTrip(new MovementDoneReport(5, true, 287.1, 500.6, 713.9, 0.09, 0.05, 0.07));

        Assert.True(done.Completed);
        Assert.Equal(new[] { 287.1, 500.6, 713.9, 0.09, 0.05, 0.07 },
            new[] { done.Platform10Milliseconds, done.Platform50Milliseconds, done.Platform90Milliseconds,
                    done.BendMillimetres, done.EndErrorMillimetres, done.ModelRmsMillimetres });
    }

    [Fact]
    public void Another_protocol_version_is_refused()
    {
        var frame = MessageCodec.Encode(new Heartbeat());
        frame[MessageCodec.LengthPrefixBytes] = 2;

        var error = Assert.Throws<FormatException>(() => MessageCodec.Decode(frame.AsSpan(MessageCodec.LengthPrefixBytes)));
        Assert.Contains("version 2", error.Message);
    }

    [Fact]
    public void A_cut_message_is_refused_rather_than_half_read()
    {
        var frame = MessageCodec.Encode(new StartRequest(3, new Timestamp(42)));

        Assert.Throws<FormatException>(() =>
            MessageCodec.Decode(frame.AsSpan(MessageCodec.LengthPrefixBytes, frame.Length - MessageCodec.LengthPrefixBytes - 1)));
    }

    [Fact]
    public void Bytes_left_over_are_refused()
    {
        var frame = MessageCodec.Encode(new Heartbeat());
        var longer = new byte[frame.Length + 1];
        frame.CopyTo(longer, 0);

        Assert.Throws<FormatException>(() => MessageCodec.Decode(longer.AsSpan(MessageCodec.LengthPrefixBytes)));
    }

    [Fact]
    public void A_movement_id_of_zero_is_refused_on_arrival()
    {
        var frame = MessageCodec.Encode(new StartRequest(0, new Timestamp(42)));
        var prepare = MessageCodec.Encode(PrepareRequest.For(1, LabSetup.Intended()));
        prepare[MessageCodec.LengthPrefixBytes + 4] = 0;

        Assert.IsType<StartRequest>(MessageCodec.Decode(frame.AsSpan(MessageCodec.LengthPrefixBytes)));
        Assert.Throws<FormatException>(() => MessageCodec.Decode(prepare.AsSpan(MessageCodec.LengthPrefixBytes)));
    }

    /// <summary>A length that big means the reader has lost its place in the stream.</summary>
    [Fact]
    public void An_impossible_length_is_refused()
    {
        var prefix = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(prefix, 1 << 20);

        Assert.Throws<FormatException>(() => MessageCodec.ReadBodyLength(prefix));
    }
}
