using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Threading;

using Simph.Core.MotionProtocol;
using Simph.Core.Time;
using Simph.Moog;
using Simph.Moog.Protocol;
using Simph.Moog.Simulation;
using Simph.Motion;
using Simph.MotionLink;

namespace Simph.Core.Tests;

/// <summary>
/// The whole daemon on this machine: its 1 kHz loop talking UDP to a fake MBC,
/// a client on loopback TCP, telemetry on disk. The fake rises and parks in
/// tenths of a second instead of seconds, and a lost client is waited for 1 s
/// instead of 10, so each test takes a few seconds of real time.
/// </summary>
public class MotionDaemonTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    private sealed class Bench : IDisposable
    {
        public readonly SystemClock Clock = new SystemClock();
        public readonly FakeMbcServer Mbc;
        public readonly MotionDaemon Daemon;
        public readonly string Folder = Path.Combine(Path.GetTempPath(), "simph-motion-" + Guid.NewGuid().ToString("N"));

        /// <summary>Each bench its own ring, so that tests and a daemon running for real never share one.</summary>
        public readonly string Ring = "Simph.Motion.Telemetry.test-" + Guid.NewGuid().ToString("N");

        public Bench()
        {
            Mbc = new FakeMbcServer(new IPEndPoint(IPAddress.Loopback, 0), Clock, new MbcTimings(
                powerUp: TimeSpan.FromMilliseconds(200), rise: TimeSpan.FromMilliseconds(300),
                park: TimeSpan.FromMilliseconds(300), parkTail: TimeSpan.FromMilliseconds(100)));

            Daemon = new MotionDaemon(new DaemonOptions(RigSetup.Load(RigSetup.DefaultPath),
                new IPEndPoint(IPAddress.Loopback, 0), Mbc.EndPoint, 0, Folder,
                StatusResponseWord.Build(1000), new ServiceTimings(lostClientHold: TimeSpan.FromSeconds(1)),
                echoEvents: false, telemetryRingName: Ring));
        }

        public MotionClient Connect()
        {
            var client = new MotionClient(Daemon.ClientPort);
            Assert.NotNull(client.WaitForState(ServiceState.Ready, Wait));
            return client;
        }

        public void Engage(MotionClient client)
        {
            client.Send(new EngageRequest());
            Assert.NotNull(client.WaitForState(ServiceState.Holding, Wait));
        }

        public void Start(MotionClient client, int id)
        {
            client.Send(PrepareRequest.For(id, LabSetup.Intended()));
            Assert.NotNull(client.WaitFor<PreparedReply>(Wait, r => r.MovementId == id));

            client.Send(new StartRequest(id, Clock.Now + TimeSpan.FromMilliseconds(100)));
            Assert.NotNull(client.WaitFor<StartedReply>(Wait, r => r.MovementId == id));
        }

        public void WaitForMbc(MachineState state)
        {
            var deadline = DateTime.UtcNow + Wait;
            while (Mbc.State != state)
            {
                Assert.True(DateTime.UtcNow < deadline, $"the fake MBC is still {Mbc.State}; wanted {state}");
                Thread.Sleep(5);
            }
        }

        public void Dispose()
        {
            Daemon.Dispose();
            Mbc.Dispose();
            try { Directory.Delete(Folder, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Engage_move_and_park_over_the_network_with_telemetry_on_disk()
    {
        using var bench = new Bench();
        using var client = bench.Connect();

        bench.Engage(client);
        bench.Start(client, 1);

        var done = client.WaitFor<MovementDoneReport>(Wait);
        Assert.NotNull(done);
        Assert.True(done!.Completed);
        Assert.InRange(done.Platform50Milliseconds, 400, 700);

        client.Send(new ParkRequest());
        Assert.NotNull(client.WaitForState(ServiceState.Ready, Wait));

        bench.Daemon.RequestShutdown("the test");
        bench.Daemon.WaitUntilStopped();
        bench.Daemon.Dispose();

        var events = File.ReadAllText(Path.Combine(bench.Folder, "events.log"));
        Assert.Contains("return to neutral prepared", events);
        Assert.Contains("back at neutral; parking", events);
        Assert.DoesNotContain("Refused", events);

        Assert.Equal(SentCsv.Header, FirstLine(Path.Combine(bench.Folder, "sent.csv.gz")));
        Assert.Equal(ReceivedCsv.Header, FirstLine(Path.Combine(bench.Folder, "received.csv.gz")));
    }

    /// <summary>What Unity will see: every slot of the loop, in order, with the engage in it.</summary>
    [Fact]
    public void The_telemetry_ring_carries_every_slot_to_a_reader()
    {
        using var bench = new Bench();
        using var ring = TelemetryRingReader.TryOpen(bench.Ring, out string reason);
        Assert.True(ring != null, reason);
        using var client = bench.Connect();

        var records = new List<TelemetryRecord>();
        client.Send(new EngageRequest());

        var deadline = DateTime.UtcNow + Wait;
        while (!records.Any(r => r.State == ServiceState.Holding))
        {
            Assert.True(DateTime.UtcNow < deadline, "no Holding in the ring");
            ring!.ReadNew(records);
            Thread.Sleep(11);   // a 90 Hz frame
        }

        Assert.Equal(0, ring!.Lost);
        for (int i = 1; i < records.Count; i++)
        {
            // One record per pass of the loop; a slot the loop dropped shows as 2 ms between them.
            Assert.Equal(records[i - 1].Index + 1, records[i].Index);
            long stepNs = records[i].Slot.Nanoseconds - records[i - 1].Slot.Nanoseconds;
            Assert.True(stepNs > 0 && stepNs % 1_000_000 == 0, $"{stepNs} ns between slots");
        }

        Assert.Contains(records, r => r.State == ServiceState.Engaging && r.MachineStateCode == (byte)MachineState.Standby);
        var last = records.Last();
        Assert.Equal((byte)MachineState.Engaged, last.MachineStateCode);
        Assert.True(last.HasReply && last.HasReportedPose);
    }

    /// <summary>
    /// Unity crashes mid-movement: the movement finishes, the platform holds,
    /// and it parks once the hold, counted from the loss, runs out.
    /// </summary>
    [Fact]
    public void A_client_that_vanishes_mid_movement_leaves_the_platform_parked()
    {
        using var bench = new Bench();
        var client = bench.Connect();

        bench.Engage(client);
        bench.Start(client, 1);
        Thread.Sleep(300);
        client.Dispose();

        Thread.Sleep(800);
        Assert.Equal(MachineState.Engaged, bench.Mbc.State);

        bench.WaitForMbc(MachineState.Parking);
        bench.WaitForMbc(MachineState.Ready);
    }

    [Fact]
    public void A_second_client_is_turned_away()
    {
        using var bench = new Bench();
        using var first = bench.Connect();
        using var second = new MotionClient(bench.Daemon.ClientPort);

        var refused = second.WaitFor<RefusedReply>(Wait);
        Assert.NotNull(refused);
        Assert.Contains("another client", refused!.Reason);
        Assert.NotNull(first.WaitForState(ServiceState.Ready, Wait));
    }

    [Fact]
    public void A_silent_MBC_is_reported_to_the_client()
    {
        using var bench = new Bench();
        using var client = bench.Connect();

        bench.Mbc.Answering = false;
        Assert.NotNull(client.WaitForState(ServiceState.NoMachine, Wait));

        bench.Mbc.Answering = true;
        Assert.NotNull(client.WaitForState(ServiceState.Ready, Wait));
    }

    /// <summary>
    /// The service acts on the MBC's state only, so a fault word showed nowhere
    /// but in the telemetry; it was found there after a park on 2026-11-30.
    /// </summary>
    [Fact]
    public void A_change_of_the_MBC_fault_words_is_written_to_the_event_log()
    {
        using var bench = new Bench();
        using var client = bench.Connect();

        bench.Mbc.Do((mbc, now) => mbc.InjectFault(MachineState.Fault2, now));
        Assert.NotNull(client.WaitForState(ServiceState.Fault, Wait));

        bench.Daemon.Dispose();
        Assert.Contains("MBC fault words 00000001 00000000 00000000 in Fault2",
            File.ReadAllText(Path.Combine(bench.Folder, "events.log")));
    }

    private static string? FirstLine(string gzipPath)
    {
        using var reader = new StreamReader(new GZipStream(File.OpenRead(gzipPath), CompressionMode.Decompress));
        return reader.ReadLine();
    }
}
