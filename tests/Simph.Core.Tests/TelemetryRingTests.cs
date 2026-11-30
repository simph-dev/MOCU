using System;
using System.Collections.Generic;
using System.IO.MemoryMappedFiles;

using Simph.Core.Geometry;
using Simph.Core.MotionProtocol;
using Simph.Core.Time;
using Simph.MotionLink;

namespace Simph.Core.Tests;

/// <summary>
/// The telemetry ring between the daemon and Unity, written and read through
/// real shared memory in this one process.
/// </summary>
public class TelemetryRingTests
{
    private static string NewName() => "Simph.Motion.Telemetry.test-" + Guid.NewGuid().ToString("N");

    private static TelemetryRecord Record(long index) => new TelemetryRecord(
        index, new Timestamp(1_000_000_000 + index * 1_000_000),
        new Pose6(0.001 * index, -0.002, 0.003, 0.1, -0.2, -0.22),
        ServiceState.Moving, 3, 7, hasReply: true, new Timestamp(999_000_000 + index * 1_000_000),
        hasReportedPose: index % 2 == 0, new Pose6(0.0001, 0.0002, 0.0003, 0.11, -0.19, -0.221),
        0x10000000, 2, 3);

    [Fact]
    public void A_record_reads_back_field_for_field()
    {
        var bytes = new byte[TelemetryRing.RecordBytes];
        var written = Record(42);

        TelemetryRing.WriteRecord(bytes, written);
        var read = TelemetryRing.ReadRecord(bytes);

        Assert.Equal(43, TelemetryRing.ReadSequence(bytes));
        Assert.Equal(written.Index, read.Index);
        Assert.Equal(written.Slot, read.Slot);
        Assert.Equal(written.Commanded, read.Commanded);
        Assert.Equal(written.State, read.State);
        Assert.Equal(written.MachineStateCode, read.MachineStateCode);
        Assert.Equal(written.MovementId, read.MovementId);
        Assert.Equal(written.HasReply, read.HasReply);
        Assert.Equal(written.ReplyReceived, read.ReplyReceived);
        Assert.Equal(written.HasReportedPose, read.HasReportedPose);
        Assert.Equal(written.Reported, read.Reported);
        Assert.Equal(written.FaultWord1, read.FaultWord1);
        Assert.Equal(written.FaultWord2, read.FaultWord2);
        Assert.Equal(written.FaultWord3, read.FaultWord3);
    }

    [Fact]
    public void A_reader_gets_what_was_written_after_it_opened_in_order()
    {
        string name = NewName();
        using var writer = new TelemetryRingWriter(name, instance: 1);
        for (long i = 0; i < 3; i++) writer.Write(Record(i));

        using var reader = TelemetryRingReader.TryOpen(name, out string reason);
        Assert.True(reader != null, reason);

        for (long i = 3; i < 10; i++) writer.Write(Record(i));
        var records = new List<TelemetryRecord>();

        Assert.Equal(7, reader!.ReadNew(records));
        Assert.Equal(new long[] { 3, 4, 5, 6, 7, 8, 9 }, records.ConvertAll(r => r.Index));
        Assert.Equal(Record(5).Commanded, records[2].Commanded);

        Assert.Equal(0, reader.ReadNew(records));
        Assert.Equal(0, reader.Lost);
    }

    /// <summary>Unity stalled for more than a minute: the oldest records are gone, and it is told how many.</summary>
    [Fact]
    public void A_reader_that_falls_a_whole_ring_behind_counts_what_it_lost()
    {
        string name = NewName();
        using var writer = new TelemetryRingWriter(name, instance: 1);
        using var reader = TelemetryRingReader.TryOpen(name, out _);

        for (long i = 0; i < TelemetryRing.Capacity + 10; i++) writer.Write(Record(i));
        var records = new List<TelemetryRecord>();

        Assert.Equal(TelemetryRing.Capacity, reader!.ReadNew(records));
        Assert.Equal(10, reader.Lost);
        Assert.Equal(10, records[0].Index);
    }

    [Fact]
    public void A_daemon_restart_is_noticed_and_only_the_new_daemon_s_records_are_read()
    {
        string name = NewName();
        using var first = new TelemetryRingWriter(name, instance: 1);
        for (long i = 0; i < 50; i++) first.Write(Record(i));

        using var reader = TelemetryRingReader.TryOpen(name, out _);
        var records = new List<TelemetryRecord>();

        // The reader keeps the shared memory alive; the next daemon takes it over.
        using var second = new TelemetryRingWriter(name, instance: 2);
        Assert.Equal(0, reader!.ReadNew(records));
        Assert.True(reader.DaemonRestarted);

        for (long i = 0; i < 5; i++) second.Write(Record(i));
        Assert.Equal(5, reader.ReadNew(records));
        Assert.False(reader.DaemonRestarted);
        Assert.Equal(0, records[0].Index);
    }

    [Fact]
    public void No_daemon_and_foreign_memory_are_told_apart_from_a_ring()
    {
        Assert.Null(TelemetryRingReader.TryOpen(NewName(), out string none));
        Assert.Contains("not running", none);

        string name = NewName();
        using var foreign = MemoryMappedFile.CreateNew(name, TelemetryRing.TotalBytes);
        Assert.Null(TelemetryRingReader.TryOpen(name, out string notARing));
        Assert.Contains("not a telemetry ring", notARing);
    }
}
