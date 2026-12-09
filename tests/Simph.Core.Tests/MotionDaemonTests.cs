using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Threading;

using Simph.Core.Geometry;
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
[Collection(RealTimeTests.Name)]
public class MotionDaemonTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    private sealed class Bench : IDisposable
    {
        public readonly SystemClock Clock = new SystemClock();
        public readonly FakeMbcServer Mbc;
        public readonly MotionDaemon Daemon;
        public readonly string Folder;

        public Bench(TimeSpan? idleExit = null, string? folder = null, double? stopLogsBelowFreeGigabytes = null, int clientPort = 0)
        {
            Folder = folder ?? Path.Combine(Path.GetTempPath(), "simph-motion-" + Guid.NewGuid().ToString("N"));

            Mbc = new FakeMbcServer(new IPEndPoint(IPAddress.Loopback, 0), Clock, new MbcTimings(
                powerUp: TimeSpan.FromMilliseconds(200), rise: TimeSpan.FromMilliseconds(300),
                park: TimeSpan.FromMilliseconds(300), parkTail: TimeSpan.FromMilliseconds(100),
                silenceTimeout: TimeSpan.FromSeconds(1)));

            Daemon = new MotionDaemon(new DaemonOptions(RigSetup.Load(RigSetup.DefaultPath),
                new IPEndPoint(IPAddress.Loopback, 0), Mbc.EndPoint, clientPort, Folder,
                StatusResponseWord.Build(1000), new ServiceTimings(lostClientHold: TimeSpan.FromSeconds(1)),
                echoEvents: false, idleExit: idleExit, simulatedMbc: true,
                stopLogsBelowFreeGigabytes: stopLogsBelowFreeGigabytes));
        }

        public string Events => File.ReadAllText(Path.Combine(Folder, "events.log"));

        /// <summary>events.log as its JSON lines; read once the daemon is disposed, so every line is there.</summary>
        public List<Newtonsoft.Json.Linq.JObject> EventLines() =>
            File.ReadAllLines(Path.Combine(Folder, "events.log")).Select(Newtonsoft.Json.Linq.JObject.Parse).ToList();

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

            // Whatever the test did, the stream never jumped while the platform was up.
            Pose6 largest = default;
            Mbc.Do((mbc, _) => largest = mbc.LargestStep);
            Mbc.Dispose();
            Assert.True(largest.Surge <= 0.001 && largest.Sway <= 0.001 && largest.Heave <= 0.0006,
                $"the command stepped {largest} in one frame while the fake MBC was engaged");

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

    /// <summary>
    /// What Unity draws the platform and the loop's dashboard from: a status every
    /// 10 ms while the platform is up, with the MBC's own pose and the loop's counts.
    /// </summary>
    [Fact]
    public void While_up_the_status_comes_every_10_ms_with_the_reported_pose_and_the_loop()
    {
        using var bench = new Bench();
        using var client = bench.Connect();
        bench.Engage(client);

        // Each status as it comes: the client keeps only the latest, so this waits
        // every time for one newer than the last it saw.
        var statuses = new List<StatusReport>();
        var latest = client.LastStatus!;
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(1);
        while (DateTime.UtcNow < until)
        {
            var seen = latest;
            var status = client.WaitForStatus(TimeSpan.FromMilliseconds(200), s => s.At.Nanoseconds > seen.At.Nanoseconds);
            if (status == null) continue;

            statuses.Add(status);
            latest = status;
        }

        Assert.InRange(statuses.Count, 80, 120);
        Assert.All(statuses, s => Assert.NotNull(s.ReportedPose));

        // The totals account for every slot of the loop between the first and the
        // last, and the MBC replied between every two.
        var first = statuses.First();
        var last = statuses.Last();
        long slots = last.Loop.SlotsSent + last.Loop.SlotsDropped - first.Loop.SlotsSent - first.Loop.SlotsDropped;
        double spanMs = (last.At.Nanoseconds - first.At.Nanoseconds) / 1e6;
        Assert.InRange(slots, spanMs - 1, spanMs + 1);
        for (int i = 1; i < statuses.Count; i++)
            Assert.True(statuses[i].Loop.RepliesReceived > statuses[i - 1].Loop.RepliesReceived);
        Assert.Equal(string.Empty, last.Problem);
    }

    /// <summary>
    /// Fable's S5: every status went into the client's queue, 100 a second, so the
    /// Editor paused for a while found a backlog and drew the past. Now the queue
    /// holds only the replies, and the status is the latest.
    /// </summary>
    [Fact]
    public void A_client_that_does_not_read_for_a_second_finds_no_backlog_and_the_latest_status()
    {
        using var bench = new Bench();
        using var client = bench.Connect();
        bench.Engage(client);
        while (client.Received.TryTake(out _)) { }

        Thread.Sleep(1000);

        Assert.Empty(client.Received);
        var status = client.LastStatus!;
        double ageMs = (bench.Clock.Now.Nanoseconds - status.At.Nanoseconds) / 1e6;
        Assert.InRange(ageMs, 0, 50);
        Assert.Throws<ArgumentException>(() => client.WaitFor<StatusReport>(TimeSpan.Zero));
    }

    /// <summary>The daemon's own pieces of a run, beside the telemetry: run.json and events.log as JSON lines.</summary>
    [Fact]
    public void Each_run_says_what_it_was_and_logs_every_event_as_a_line_of_JSON()
    {
        var bench = new Bench();
        using (var client = bench.Connect())
        {
            bench.Engage(client);
        }

        bench.Daemon.RequestShutdown("the test");
        bench.Daemon.WaitUntilStopped();
        bench.Daemon.Dispose();

        var run = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(Path.Combine(bench.Folder, "run.json")));
        Assert.True(run.Value<bool>("simulatedMbc"));
        Assert.Equal(MessageJson.Protocol, run.Value<int>("protocol"));
        Assert.True(run.Value<long>("originNs") > 0);

        var lines = File.ReadAllLines(Path.Combine(bench.Folder, "events.log"));
        var events = lines.Select(Newtonsoft.Json.Linq.JObject.Parse).ToList();
        Assert.Contains(events, e => e.Value<string>("kind") == "request" && e["msg"]?.Value<string>("type") == "Engage");
        Assert.Contains(events, e => e.Value<string>("kind") == "state" && e["msg"]?.Value<string>("state") == "Holding");
        Assert.All(events, e => Assert.True(e.Value<double>("tS") >= 0));

        bench.Mbc.Dispose();
        Directory.Delete(bench.Folder, recursive: true);
    }

    /// <summary>
    /// Unity crashes mid-movement: the movement finishes (a 1 s movement ends
    /// sooner than any brake), the platform holds, and it parks once the hold,
    /// counted from the loss, runs out. The order and the times come from
    /// events.log, not from when this thread looked.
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

        bench.WaitForMbc(MachineState.Parking);
        bench.WaitForMbc(MachineState.Ready);
        bench.Daemon.Dispose();

        var events = bench.EventLines();
        double When(string kind, string text) =>
            events.First(e => e.Value<string>("kind") == kind && e.Value<string>("text")!.Contains(text)).Value<double>("tS");

        double lost = When("state", "client disconnected");
        double done = When("state", "movement 1 done");
        double parking = When("state", "state Parking");

        Assert.True(lost < done, $"lost at {lost} s, the movement done at {done} s");
        Assert.True(done < parking, $"the movement done at {done} s, parking at {parking} s");
        Assert.InRange(parking - lost, 0.99, 1.2);
        Assert.Contains(events, e => e.Value<string>("kind") == "check" && e["msg"]?.Value<bool>("completed") == true);
    }

    /// <summary>
    /// The brake end to end: prepared on the thread pool, swapped in by the loop, and
    /// reported to the client as stopped, with where the platform stopped. events.log
    /// says how long the brake took to prepare, against the 500 ms it is given.
    /// </summary>
    [Fact]
    public void A_long_movement_stopped_over_the_network_is_braked_and_reported_stopped_where_it_ended()
    {
        using var bench = new Bench();
        using var client = bench.Connect();
        bench.Engage(client);

        var plan = LabSetup.Stimulus(LabSetup.WidestHeadingDegrees, TimeSpan.FromSeconds(5));
        client.Send(PrepareRequest.For(1, plan));
        Assert.NotNull(client.WaitFor<PreparedReply>(Wait, r => r.MovementId == 1));
        client.Send(new StartRequest(1, bench.Clock.Now + TimeSpan.FromMilliseconds(100)));
        Assert.NotNull(client.WaitFor<StartedReply>(Wait, r => r.MovementId == 1));

        Thread.Sleep(1000);
        client.Send(new StopRequest());

        var done = client.WaitFor<MovementDoneReport>(TimeSpan.FromSeconds(10));
        Assert.NotNull(done);
        Assert.True(done!.Stopped);
        Assert.False(done.Completed);
        Assert.InRange(done.EndPose.Surge - plan.From.Surge, 0.001, plan.Displacement.Surge * 0.5);
        Assert.NotNull(client.WaitForState(ServiceState.Holding, Wait));

        bench.Daemon.Dispose();
        Assert.Contains(bench.EventLines(), e => e.Value<string>("text")!.Contains("brake of movement 1") &&
                                                 e.Value<string>("text")!.Contains("prepared: MotionPlan"));
    }

    /// <summary>
    /// On the platform 2026-12-10 a park braked a movement and began the return to
    /// neutral 40 ms after the brake ended; the check measured the brake over the
    /// whole 500 ms tail, the return's start with it, and reported an end error of
    /// 3.74 mm for a brake that ended within 0.02 mm. The check stops where the
    /// commands leave the movement's end.
    /// </summary>
    [Fact]
    public void A_movement_parked_under_way_is_measured_only_until_the_return_to_neutral_begins()
    {
        using var bench = new Bench();
        using var client = bench.Connect();
        bench.Engage(client);

        var plan = LabSetup.Stimulus(LabSetup.WidestHeadingDegrees, TimeSpan.FromSeconds(5));
        client.Send(PrepareRequest.For(1, plan));
        Assert.NotNull(client.WaitFor<PreparedReply>(Wait, r => r.MovementId == 1));
        client.Send(new StartRequest(1, bench.Clock.Now + TimeSpan.FromMilliseconds(100)));
        Assert.NotNull(client.WaitFor<StartedReply>(Wait, r => r.MovementId == 1));

        Thread.Sleep(1500);
        client.Send(new ParkRequest());

        var done = client.WaitFor<MovementDoneReport>(TimeSpan.FromSeconds(10));
        Assert.NotNull(done);
        Assert.True(done!.Stopped);
        Assert.True(done.EndErrorMillimetres < 0.3, $"end error {done.EndErrorMillimetres:F2} mm");
        Assert.True(done.ModelRmsMillimetres < 0.3, $"model rms {done.ModelRmsMillimetres:F2} mm");
        Assert.NotNull(client.WaitForState(ServiceState.Ready, TimeSpan.FromSeconds(15)));
    }

    /// <summary>Fable's S10: a movement near a limit leaves its warning in events.log as well as in Prepared.</summary>
    [Fact]
    public void A_warning_of_the_checks_goes_to_the_client_and_to_the_event_log()
    {
        using var bench = new Bench();
        using var client = bench.Connect();

        client.Send(PrepareRequest.For(1, LabSetup.Stimulus(LabSetup.WidestHeadingDegrees, TimeSpan.FromSeconds(0.95))));
        var prepared = client.WaitFor<PreparedReply>(Wait, r => r.MovementId == 1);
        Assert.Contains("Surge", prepared!.Warnings);

        bench.Daemon.Dispose();
        Assert.Contains(bench.EventLines(), e => e.Value<string>("kind") == "request" &&
                                                 e.Value<string>("text")!.Contains("<- Prepare 1") &&
                                                 e.Value<string>("text")!.Contains("warnings: [Warning] Surge"));
    }

    /// <summary>
    /// Review S1: the writer used to ask a dead connection for its stream outside its
    /// own try, and the error counted as the listener failing, so the daemon parked
    /// and left at once. A 15 s movement takes a few hundred ms to prepare, which
    /// keeps the reader busy while statuses go out to the closed connection.
    /// </summary>
    [Fact]
    public void A_client_that_drops_while_a_movement_is_prepared_is_waited_for_and_the_daemon_stays()
    {
        using var bench = new Bench();
        var client = bench.Connect();
        bench.Engage(client);

        client.Send(PrepareRequest.For(1, LabSetup.Stimulus(LabSetup.WidestHeadingDegrees, TimeSpan.FromSeconds(15))));
        client.Dispose();

        bench.WaitForMbc(MachineState.Parking);
        bench.WaitForMbc(MachineState.Ready);
        Thread.Sleep(200);
        Assert.False(bench.Daemon.HasStopped, "the daemon left after a client dropped");
        bench.Daemon.Dispose();

        var events = bench.EventLines();
        Assert.DoesNotContain(events, e => e.Value<string>("kind") == "failure");

        double When(string text) =>
            events.First(e => e.Value<string>("kind") == "state" && e.Value<string>("text")!.Contains(text)).Value<double>("tS");
        Assert.InRange(When("state Parking") - When("client disconnected"), 0.99, 1.2);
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

    private static void WaitUntilStopped(MotionDaemon daemon, TimeSpan limit)
    {
        var deadline = DateTime.UtcNow + limit;
        while (!daemon.HasStopped)
        {
            Assert.True(DateTime.UtcNow < deadline, $"the daemon still runs after {limit.TotalSeconds:F0} s");
            Thread.Sleep(20);
        }
    }

    [Fact]
    public void With_the_platform_down_and_no_client_the_daemon_leaves_by_itself()
    {
        using var bench = new Bench(idleExit: TimeSpan.FromMilliseconds(500));

        WaitUntilStopped(bench.Daemon, TimeSpan.FromSeconds(5));
        bench.Daemon.Dispose();
        Assert.Contains("idleness", bench.Events);
    }

    [Fact]
    public void A_client_keeps_the_daemon_from_leaving_when_idle()
    {
        using var bench = new Bench(idleExit: TimeSpan.FromMilliseconds(500));
        using var client = bench.Connect();

        Thread.Sleep(1500);
        Assert.False(bench.Daemon.HasStopped);
    }

    /// <summary>
    /// Fable's finding 6 (2026-12-01): a shutdown while the MBC was silent ended the
    /// loop at once as if the platform were down, with nothing said. Now it parks if
    /// it can, and leaves a silent MBC to its own timeout only after 5 s, in words.
    /// </summary>
    [Fact]
    public void A_shutdown_with_the_MBC_silent_and_the_platform_up_waits_then_says_it_leaves_it_to_the_MBC()
    {
        using var bench = new Bench();
        using var client = bench.Connect();
        bench.Engage(client);

        bench.Mbc.Answering = false;
        bench.Daemon.RequestShutdown("the test");

        Thread.Sleep(2000);
        Assert.False(bench.Daemon.HasStopped);

        WaitUntilStopped(bench.Daemon, TimeSpan.FromSeconds(8));
        bench.Daemon.Dispose();
        Assert.Contains("leaving with the MBC silent", bench.Events);
    }

    [Fact]
    public void A_client_of_another_protocol_hears_the_daemon_s_and_is_closed()
    {
        using var bench = new Bench();
        using var tcp = new System.Net.Sockets.TcpClient();
        tcp.Connect(IPAddress.Loopback, bench.Daemon.ClientPort);
        var stream = tcp.GetStream();

        Frames.Write(stream, new HelloMessage(1, "an old Unity", "test"));

        var reader = new FrameReader(stream);
        var hello = Assert.IsType<HelloMessage>(reader.Read());
        Assert.Equal(MessageJson.Protocol, hello.Protocol);
        Assert.Equal("Simph.Motion", hello.Program);

        // The daemon sends its Rig before it has read the client's Hello.
        Assert.IsType<RigReport>(reader.Read());

        Message? next;
        try { next = reader.Read(); }
        catch (IOException) { next = null; }
        Assert.Null(next);

        bench.Daemon.Dispose();
        Assert.Contains("speaks protocol 1", bench.Events);
    }

    /// <summary>Fable's S7: the client hears the platform right after the daemon's Hello, from the setup the daemon runs on.</summary>
    [Fact]
    public void A_client_hears_the_rig_after_the_daemon_s_Hello_from_the_daemon_s_own_setup()
    {
        using var bench = new Bench();
        using var client = bench.Connect();

        Assert.True(client.Daemon.Simulated);
        var rig = client.Rig;
        Assert.NotNull(rig);

        var setup = RigSetup.Load(RigSetup.DefaultPath);
        Assert.Equal(setup.Name, rig.Name);
        Assert.Equal(setup.Neutral, rig.Neutral);
        Assert.Equal(setup.Envelope.MaxDuration, rig.Envelope.MaxDuration);
        Assert.Equal(setup.Envelope[Axis.Heave].MinPosition, rig.Envelope[Axis.Heave].MinPosition);
        Assert.Equal(setup.Envelope.Legs!.LongestMetres, rig.Envelope.Legs!.LongestMetres);
        Assert.Equal(setup.Model.DriveLag, rig.Model.DriveLag);
        Assert.Equal(setup.Calibrations.Select(c => c.Id), rig.Calibrations.Select(c => c.Id));
        Assert.Equal(Path.GetFullPath(bench.Folder), rig.RunFolder);

        var run = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(Path.Combine(bench.Folder, "run.json")));
        Assert.Equal(run.Value<long>("originNs"), rig.Origin.Nanoseconds);
    }

    /// <summary>
    /// Fable's S6, decision 7 of 2026-12-07: a client that asked for the platform
    /// leaves a daemon of the simulated MBC before it says Hello, so the daemon
    /// never counts it as connected; one that asked for the simulator stays.
    /// </summary>
    [Fact]
    public void A_client_that_asked_for_the_platform_leaves_a_simulated_daemon_before_its_Hello()
    {
        using var bench = new Bench();

        using (var wrong = new MotionClient(bench.Daemon.ClientPort, "wrong client", simulated: false))
        {
            Assert.False(wrong.Connected);
            Assert.True(wrong.DrivesOtherMachine);
            Assert.Contains("drives the simulated MBC, and the platform was asked for", wrong.DisconnectReason);
        }

        MotionClient? right = null;
        var deadline = DateTime.UtcNow + Wait;
        while (right == null || !right.Connected)
        {
            // Until the daemon has seen the first one go: it takes one client at a time.
            right?.Dispose();
            Assert.True(DateTime.UtcNow < deadline, "the daemon never took the right client");
            right = new MotionClient(bench.Daemon.ClientPort, "right client", simulated: true);
        }

        using (right)
        {
            Assert.NotNull(right.WaitForState(ServiceState.Ready, Wait));
        }

        bench.Daemon.Dispose();
        Assert.DoesNotContain("client is wrong client", bench.Events);
        Assert.Contains("client is right client", bench.Events);
    }

    /// <summary>Decision 9 of 2026-12-07: a reply to a closed connection is lost, so the next client hears of the drop.</summary>
    [Fact]
    public void A_movement_prepared_before_the_connection_closed_is_dropped_to_the_next_client()
    {
        using var bench = new Bench();
        using (var first = bench.Connect())
        {
            bench.Engage(first);
            first.Send(PrepareRequest.For(1, LabSetup.Intended()));
            Assert.NotNull(first.WaitFor<PreparedReply>(Wait, r => r.MovementId == 1));
        }

        using var second = ConnectWhenFree(bench);
        var dropped = second.WaitFor<DroppedReply>(Wait);
        Assert.NotNull(dropped);
        Assert.Equal((1, "the client's connection closed"), (dropped!.MovementId, dropped.Reason));
    }

    [Fact]
    public void A_client_tells_why_a_daemon_of_another_protocol_closed_on_it()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var server = new Thread(() =>
        {
            using var accepted = listener.AcceptTcpClient();
            Frames.Write(accepted.GetStream(), new HelloMessage(99, "Simph.Motion", "from the future"));
            Thread.Sleep(500);
        });
        server.Start();

        using var client = new MotionClient(port);
        var deadline = DateTime.UtcNow + Wait;
        while (client.Connected) { Assert.True(DateTime.UtcNow < deadline); Thread.Sleep(10); }

        Assert.Contains("speaks protocol 99", client.DisconnectReason);
        server.Join();
        listener.Stop();
    }

    /// <summary>
    /// Decision 12 of 2026-12-07: Send wrote to the socket on the caller's thread, so
    /// a daemon that stopped reading could freeze Unity's main thread once the socket's
    /// buffers were full. Now it queues and returns.
    /// </summary>
    [Fact]
    public void Send_returns_at_once_when_the_daemon_has_stopped_reading()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var release = new ManualResetEventSlim(false);

        // A daemon that introduces itself and then reads nothing.
        var server = new Thread(() =>
        {
            using var accepted = listener.AcceptTcpClient();
            var stream = accepted.GetStream();
            Frames.Write(stream, new HelloMessage(MessageJson.Protocol, "Simph.Motion", "test", "simulated MBC", simulated: true));
            Frames.Write(stream, new RigReport("test rig", LabSetup.Neutral, LabSetup.Envelope, LabSetup.Model,
                Array.Empty<RigCalibration>(), "", new Timestamp(0)));
            release.Wait(Wait);
        });
        server.Start();

        using var client = new MotionClient(port, "test", simulated: true);
        Assert.True(client.Connected);

        // About 9 MB of requests, far beyond what loopback's buffers hold unread.
        var request = PrepareRequest.For(1, LabSetup.Intended());
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 30_000; i++) Assert.True(client.Send(request));
        watch.Stop();

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"30 000 sends took {watch.Elapsed.TotalMilliseconds:F0} ms");

        // Closing waits for the queue to go out, but not for ever: Unity leaves Play
        // mode on its main thread.
        watch.Restart();
        client.Dispose();
        watch.Stop();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1.5), $"closing took {watch.Elapsed.TotalMilliseconds:F0} ms");
        Assert.False(client.Connected);

        release.Set();
        server.Join();
        listener.Stop();
    }

    /// <summary>Fable's finding 2: a disk that fails ended the daemon, and only while the platform was up.</summary>
    [Fact]
    public void A_log_folder_that_cannot_be_written_is_reported_and_the_platform_still_runs()
    {
        // A file where the run's folder should go: nothing can be created in it.
        string blocker = Path.GetTempFileName();

        try
        {
            using var bench = new Bench(folder: blocker);
            using var client = bench.Connect();
            bench.Engage(client);

            var status = client.WaitForStatus(Wait, s => s.Problem.Length > 0);
            Assert.NotNull(status);
            Assert.Contains("telemetry is not being written", status!.Problem);

            client.Send(new ParkRequest());
            Assert.NotNull(client.WaitForState(ServiceState.Ready, Wait));
        }
        finally
        {
            File.Delete(blocker);
        }
    }

    /// <summary>
    /// The developer's limit (2026-12-05): no telemetry once the log drive is down to
    /// a set free space, said in the status; the platform is unaffected. Played here
    /// with a limit above any drive's size.
    /// </summary>
    [Fact]
    public void Below_the_free_space_limit_the_telemetry_stops_and_the_status_says_so()
    {
        using var bench = new Bench(stopLogsBelowFreeGigabytes: 1e9);
        using var client = bench.Connect();

        var status = client.WaitForStatus(Wait, s => s.Problem.Length > 0);
        Assert.NotNull(status);
        Assert.Contains("GB free on the log drive", status!.Problem);
        Assert.Contains("logs.stopBelowFreeGigabytes", status.Problem);

        bench.Engage(client);
        Assert.False(File.Exists(Path.Combine(bench.Folder, "sent.csv.gz")));
        Assert.True(File.Exists(Path.Combine(bench.Folder, "events.log")));
    }

    /// <summary>
    /// Fable's finding 5: the old connection's Disconnected could reach the loop after
    /// the new one's Connected and wipe what the new client had prepared. Now it is
    /// delivered before the place is free, and Connected only after Hello.
    /// </summary>
    [Fact]
    public void A_client_that_reconnects_at_once_keeps_what_it_prepares()
    {
        using var bench = new Bench();
        using (var first = bench.Connect()) bench.Engage(first);

        for (int round = 1; round <= 5; round++)
        {
            var client = ConnectWhenFree(bench);
            client.Send(PrepareRequest.For(round, LabSetup.Intended()));
            Assert.NotNull(client.WaitFor<PreparedReply>(Wait, r => r.MovementId == round));

            Thread.Sleep(200);
            var status = client.WaitForStatus(Wait);
            Assert.Equal(round, status!.PreparedMovementId);
            Assert.Equal(ServiceState.Holding, status.State);
            client.Dispose();
        }
    }

    /// <summary>
    /// Decision 12 queues every send for a writer thread; closing must still put on the
    /// wire what was sent before it. Unity sends Park and leaves Play mode in one frame.
    /// Found 2026-12-08: a Dispose that closed the socket at once lost a queued Hello.
    /// </summary>
    [Fact]
    public void What_a_client_sends_just_before_it_closes_reaches_the_daemon()
    {
        using var bench = new Bench();
        const int rounds = 20;

        for (int round = 0; round < rounds; round++)
        {
            var client = ConnectWhenFree(bench);
            client.Send(new StopRequest());
            client.Dispose();
        }

        // The loop takes requests in the order they came, and refuses a Start while the
        // platform is down; this refusal means it has taken every Stop before it. Its
        // own number tells it apart: the refusal of the last round's Stop comes to this
        // connection too, as every reply goes to the client connected when it is sent.
        using (var last = ConnectWhenFree(bench))
        {
            last.Send(new StartRequest(999, bench.Clock.Now));
            Assert.NotNull(last.WaitFor<RefusedReply>(Wait, r => r.MovementId == 999));
        }

        bench.Daemon.Dispose();
        int stops = bench.Events.Split('\n').Count(line => line.Contains("\"text\":\"<- Stop\""));
        Assert.Equal(rounds, stops);
    }

    /// <summary>Connects again and again until the daemon has let the last client go.</summary>
    private static MotionClient ConnectWhenFree(Bench bench)
    {
        var deadline = DateTime.UtcNow + Wait;

        while (true)
        {
            var client = new MotionClient(bench.Daemon.ClientPort);
            if (client.WaitForStatus(TimeSpan.FromMilliseconds(300)) != null) return client;

            client.Dispose();
            Assert.True(DateTime.UtcNow < deadline, "the daemon never took the client back");
        }
    }

    private static string? FirstLine(string gzipPath)
    {
        using var reader = new StreamReader(new GZipStream(File.OpenRead(gzipPath), CompressionMode.Decompress));
        return reader.ReadLine();
    }
}
