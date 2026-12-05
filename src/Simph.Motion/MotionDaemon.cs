using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using Simph.Core.Geometry;
using Simph.Core.MotionProtocol;
using Simph.Core.Time;

using Simph.Moog;
using Simph.Moog.Protocol;
using Simph.MotionLink;

namespace Simph.Motion
{
    /// <summary>Where the daemon listens, which MBC it talks to, where it writes, and when it leaves by itself.</summary>
    public sealed class DaemonOptions
    {
        public DaemonOptions(RigSetup setup, IPEndPoint host, IPEndPoint mbc, int clientPort, string logFolder,
            uint statusResponseWord, ServiceTimings? timings = null, bool echoEvents = true,
            ReturnLimits? returnLimits = null, TimeSpan? idleExit = null, bool simulatedMbc = false,
            double? stopLogsBelowFreeGigabytes = null)
        {
            StopLogsBelowFreeGigabytes = stopLogsBelowFreeGigabytes ?? setup.StopLogsBelowFreeGigabytes;
            Setup = setup;
            Host = host;
            Mbc = mbc;
            ClientPort = clientPort;
            LogFolder = logFolder;
            StatusResponseWord = statusResponseWord;
            Timings = timings ?? new ServiceTimings();
            EchoEvents = echoEvents;
            ReturnLimits = returnLimits ?? new ReturnLimits();
            IdleExit = idleExit;
            SimulatedMbc = simulatedMbc;
        }

        public RigSetup Setup { get; }
        public IPEndPoint Host { get; }
        public IPEndPoint Mbc { get; }

        /// <summary>Loopback TCP port for the client; 0 lets the system pick one.</summary>
        public int ClientPort { get; }

        /// <summary>This run's folder: run.json, events.log and the telemetry.</summary>
        public string LogFolder { get; }

        public uint StatusResponseWord { get; }
        public ServiceTimings Timings { get; }
        public bool EchoEvents { get; }
        public ReturnLimits ReturnLimits { get; }

        /// <summary>
        /// Leave once the platform has been down with no client this long; null never.
        /// The daemon outlives Unity on purpose, and this ends it when Unity is gone
        /// without saying so (a crash), as the developer asked (2026-12-01).
        /// </summary>
        public TimeSpan? IdleExit { get; }

        /// <summary>For run.json: the MBC is <see cref="Simph.Moog.Simulation.FakeMbcServer"/>, not the platform.</summary>
        public bool SimulatedMbc { get; }

        /// <summary>The telemetry stops once the log drive has this much free space or less; the rig setup's unless given.</summary>
        public double StopLogsBelowFreeGigabytes { get; }
    }


    /// <summary>
    /// The daemon's parts wired together around the 1 kHz loop.
    ///
    /// Threads, what each hands to whom, and what happens when one fails:
    /// - motion-loop (<see cref="Run"/>): the stream. The only thread that touches
    ///   <see cref="MotionService"/>; the others hand it what they have through
    ///   <c>_inbox</c> and take its output through queues, so nothing they do can hold
    ///   up a slot. If it throws, the stream stops there: the reason goes to
    ///   events.log and the MBC parks on its own timeout.
    /// - motion-check (<see cref="Check"/>): measures each finished movement against
    ///   the replies. A failure is reported for that movement; the daemon goes on.
    /// - the thread pool (<see cref="PrepareReturn"/>): the return to neutral before a
    ///   park. A failure means no return, and the service leaves the park to the MBC
    ///   after <see cref="ServiceTimings.ReturnPrepareLimit"/>.
    /// - motion-accept, motion-read, motion-write (<see cref="ClientListener"/>): the
    ///   client. Its own trouble ends its connection; a fault of the listener asks
    ///   for a shutdown, which parks first.
    /// - motion-telemetry (<see cref="TelemetryRecorder"/>) and motion-events
    ///   (<see cref="EventLog"/>): the files. A failing disk stops a file, not the daemon.
    /// - moog-receive (<see cref="MachineLink"/>): the MBC's replies. Reads through
    ///   socket errors.
    /// - In Program: a watcher of the shutdown request, and with --run-seconds a timer.
    /// </summary>
    public sealed class MotionDaemon : IDisposable
    {
        private static readonly TimeSpan StatusEveryWhileUp = TimeSpan.FromMilliseconds(10);
        private static readonly TimeSpan StatusEveryWhileDown = TimeSpan.FromMilliseconds(100);
        private static readonly TimeSpan LinkErrorsEvery = TimeSpan.FromSeconds(1);

        // A shutdown with the MBC silent this long cannot park through it: it is left
        // to the MBC's own timeout (Fable's finding 6, 2026-12-01).
        private static readonly TimeSpan LeaveSilentMbcAfter = TimeSpan.FromSeconds(5);

        // Longer than any park (the MBC gives itself 40 s) plus a return: past this,
        // something the daemon cannot see is in the way, and it stops waiting.
        private static readonly TimeSpan ShutdownGiveUpAfter = TimeSpan.FromSeconds(120);

        private readonly DaemonOptions _options;
        private readonly IClock _clock = new SystemClock();
        private readonly Timestamp _origin;
        private readonly MotionService _service;
        private readonly MachineLink _link;
        private readonly TelemetryRecorder _telemetry;
        private readonly EventLog _events;
        private readonly ClientListener _clients;
        private readonly ReturnToNeutral _return;
        private readonly PacedLoop _loop;
        private readonly Thread _loopThread;
        private readonly Thread _checker;

        private readonly ConcurrentQueue<Inbound> _inbox = new ConcurrentQueue<Inbound>();
        private readonly BlockingCollection<FinishedMovement> _toCheck = new BlockingCollection<FinishedMovement>();
        private readonly CancellationTokenSource _dropStream = new CancellationTokenSource();

        private readonly List<Message> _replies = new List<Message>();
        private readonly List<FinishedMovement> _finished = new List<FinishedMovement>();

        // Touched by the loop thread only.
        private uint _faultWord1, _faultWord2, _faultWord3;
        private int _lastStatusVersion = -1;
        private Timestamp _lastStatusAt;
        private int _slotsSent;
        private long _droppedBefore;
        private int _repliesBefore;
        private double _lateMaxMicroseconds;
        private Timestamp _linkErrorsCheckedAt;
        private int _sendFailuresBefore, _receiveFailuresBefore;
        private string _linkProblem = string.Empty;
        private string? _telemetryProblemNoted, _eventsProblemNoted;
        private Timestamp? _shutdownRequestedAt;

        private volatile bool _shutdownRequested;
        private volatile bool _finishedRunning;
        private volatile bool _disposed;
        private int _disposeCalls;
        private volatile string? _failure;

        public MotionDaemon(DaemonOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _origin = _clock.Now;

            _events = new EventLog(options.LogFolder, options.EchoEvents, _origin);
            _service = new MotionService(options.Setup.Neutral, TimeSpan.FromMilliseconds(1), options.Timings);
            _link = new MachineLink(options.Host, options.Mbc, _clock);
            _telemetry = new TelemetryRecorder(_link, options.LogFolder, _clock, _origin, options.StopLogsBelowFreeGigabytes);

            var preparer = new MovementPreparer(options.Setup.Model, options.Setup.Envelope);
            _return = new ReturnToNeutral(options.Setup.Neutral, preparer, options.ReturnLimits);
            _clients = new ClientListener(options.ClientPort, preparer, _inbox.Enqueue,
                what => _events.Write(_clock.Now, "client", what), Failed,
                options.SimulatedMbc ? "simulated MBC" : $"{options.Setup.Name} at {options.Mbc}");

            _loop = new PacedLoop(TimeSpan.FromMilliseconds(1), _clock);
            _loopThread = new Thread(Run) { Name = "motion-loop", Priority = ThreadPriority.Highest };
            _checker = new Thread(Check) { IsBackground = true, Name = "motion-check" };

            _events.Write(_origin, "daemon", $"daemon up: mbc {options.Mbc}{(options.SimulatedMbc ? " (simulated)" : "")}, " +
                                             $"host {options.Host}, clients on 127.0.0.1:{_clients.Port}, " +
                                             $"leaves when idle {(options.IdleExit == null ? "never" : $"after {options.IdleExit.Value.TotalSeconds:F0} s")}");
            _events.Write(_origin, "daemon", $"process {Environment.ProcessId}: {ProcessJob.Describe()}");
            foreach (var calibration in options.Setup.Calibrations)
                _events.Write(_origin, "daemon", $"calibration {calibration}");
            WriteRunDescription();

            _checker.Start();
            _loopThread.Start();
        }

        public int ClientPort => _clients.Port;

        /// <summary>True once the loop has ended: parked after a shutdown, or the stream dropped.</summary>
        public bool HasStopped => _finishedRunning;

        /// <summary>What failed, when the daemon ends on a fault rather than on request; null otherwise.</summary>
        public string? Failure => _failure;

        /// <summary>
        /// Parks the platform if it is up, then ends the loop once it is down.
        /// <paramref name="requestedBy"/> goes to events.log, so a run's end can be traced.
        /// </summary>
        public void RequestShutdown(string requestedBy)
        {
            if (_disposed) return;

            _shutdownRequested = true;
            _inbox.Enqueue(Inbound.Shutdown());
            _events.Write(_clock.Now, "shutdown", $"shutdown requested by {requestedBy}: parking if up, then exiting");
        }

        /// <summary>Ends the stream at once; the MBC parks by itself after its timeout.</summary>
        public void DropStream()
        {
            _events.Write(_clock.Now, "shutdown", "stream dropped; the MBC will park on its own timeout");
            _dropStream.Cancel();
        }

        public void WaitUntilStopped() => _loopThread.Join();


        // ------------------------------------------------------------ the loop

        // The loop's thread is not pinned to a processor (architecture D5 planned it).
        // Measured 2026-11-30 against the fake MBC, 73 000 slots a run: pinned and
        // free loops were late by the same 30-40 us at p99 and under 1 ms at most;
        // in the one pinned run during which Unity compiled, the loop stalled four
        // times for up to 30 ms, stuck on a processor the compiler was using.
        private void Run()
        {
            try
            {
                _loop.Run(Slot, _dropStream.Token);
            }
            catch (Exception failed)
            {
                _failure ??= "the loop";
                _events.Write(_clock.Now, "failure", $"the loop failed and the stream stops here; the MBC parks on " +
                                                     $"its own timeout if the platform is up: {failed}");
            }
            finally
            {
                _finishedRunning = true;
                _events.Write(_clock.Now, "daemon", $"loop ended; {_loop.SlotsDropped} slots dropped; garbage collections " +
                                                    $"gen0 {GC.CollectionCount(0)}, gen1 {GC.CollectionCount(1)}, gen2 {GC.CollectionCount(2)}");
            }
        }

        /// <summary>One slot of 1 ms, in this order; false ends the loop.</summary>
        private bool Slot(long slot, Timestamp at)
        {
            TakeInbox(at);

            var latest = _link.Latest;
            NoteFaultWords(latest, at);

            var step = _service.Tick(at, Reading(latest, at));
            var sent = _link.Send(slot, at, step.Command, _options.StatusResponseWord, step.Pose);
            CountSlot(at, sent);

            StartReturnIfAsked();
            SendReplies(at);
            NoteLinkErrors(at);
            SendStatus(at);
            QueueFinishedForCheck();
            LeaveIfIdle();

            return !ReadyToEnd(at, latest);
        }

        private void TakeInbox(Timestamp now)
        {
            while (_inbox.TryDequeue(out var item))
            {
                switch (item.What)
                {
                    case Inbound.Kind.Connected:
                        _service.ClientConnected(now);
                        break;

                    case Inbound.Kind.Disconnected:
                        _service.ClientDisconnected(now);
                        break;

                    case Inbound.Kind.Offer:
                        _events.Write(now, "request", $"<- Prepare {item.Movement!.Id}: {item.Movement.Plan}");
                        _service.Offer(item.Movement, now);
                        break;

                    case Inbound.Kind.Request:
                        if (!(item.Request is Heartbeat)) _events.Write(now, "request", $"<- {Describe(item.Request!)}", item.Request);
                        _service.Handle(item.Request!, now);
                        break;

                    case Inbound.Kind.Return:
                        _events.Write(now, "daemon", $"return to neutral prepared: {item.Movement!.Plan}");
                        _service.OfferReturn(item.Movement, now);
                        break;

                    case Inbound.Kind.ReturnRefused:
                        _events.Write(now, "daemon", $"return to neutral not prepared: {item.Reason}");
                        _service.ReturnRefused(item.Reason!, now);
                        break;

                    case Inbound.Kind.Shutdown:
                        _shutdownRequestedAt ??= now;
                        _service.RequestPark("shutdown requested", now);
                        break;
                }
            }
        }

        private void CountSlot(Timestamp due, Timestamp? sent)
        {
            if (sent == null) return;

            _slotsSent++;
            double late = (sent.Value.Nanoseconds - due.Nanoseconds) / 1e3;
            if (late > _lateMaxMicroseconds) _lateMaxMicroseconds = late;
        }

        // Tens of milliseconds of compensation and checks: not in the loop.
        private void StartReturnIfAsked()
        {
            if (_service.TakeReturnRequest(out var from))
                ThreadPool.QueueUserWorkItem(_ => PrepareReturn(from));
        }

        private void SendReplies(Timestamp at)
        {
            _service.DrainReplies(_replies);

            foreach (var reply in _replies)
            {
                _clients.Send(reply);
                _events.Write(at, "reply", $"-> {Describe(reply)}", reply);
            }

            _replies.Clear();
        }

        /// <summary>
        /// On every change, and every 10 ms while the platform may be up (Unity draws
        /// it from these at its frame rate) or every 100 ms while it is down.
        /// </summary>
        private void SendStatus(Timestamp at)
        {
            bool changed = _service.StatusVersion != _lastStatusVersion;
            var every = _service.IsDown ? StatusEveryWhileDown : StatusEveryWhileUp;
            if (!changed && at - _lastStatusAt < every) return;

            var status = _service.StatusWith(TakeLoopCounts(), Problems(at));
            _clients.Send(status);

            if (changed)
            {
                _events.Write(at, "state", $"state {status.State}, MBC {MachineStateName(status.MachineStateCode)}: {status.Detail}",
                    status);
            }

            _lastStatusVersion = _service.StatusVersion;
            _lastStatusAt = at;
        }

        private LoopCounts TakeLoopCounts()
        {
            long dropped = _loop.SlotsDropped;
            int replies = _link.ResponseCount;

            var counts = new LoopCounts(_slotsSent, (int)(dropped - _droppedBefore), replies - _repliesBefore, _lateMaxMicroseconds);

            _slotsSent = 0;
            _droppedBefore = dropped;
            _repliesBefore = replies;
            _lateMaxMicroseconds = 0;
            return counts;
        }

        private void QueueFinishedForCheck()
        {
            _service.DrainFinished(_finished);
            foreach (var movement in _finished) _toCheck.Add(movement);
            _finished.Clear();
        }

        private void LeaveIfIdle()
        {
            var idleExit = _options.IdleExit;
            if (idleExit == null || _shutdownRequested || _service.IdleFor < idleExit.Value) return;

            RequestShutdown($"idleness: the platform down and no client for {idleExit.Value.TotalSeconds:F0} s");
        }

        private bool ReadyToEnd(Timestamp now, LatestReply? latest)
        {
            if (!_shutdownRequested) return false;

            // Decided on the service's own stage: NoMachine in the reported state can
            // hide a platform that is up (Fable's finding 6).
            if (_service.IsDown) return true;

            var since = latest?.Received ?? _origin;
            if (now - since >= LeaveSilentMbcAfter)
            {
                _events.Write(now, "shutdown", $"leaving with the MBC silent for {LeaveSilentMbcAfter.TotalSeconds:F0} s: " +
                                               "if the platform is up, the MBC parks it on its own timeout");
                return true;
            }

            if (_shutdownRequestedAt != null && now - _shutdownRequestedAt.Value >= ShutdownGiveUpAfter)
            {
                _events.Write(now, "shutdown", $"still {_service.ReportedState} {ShutdownGiveUpAfter.TotalSeconds:F0} s after " +
                                               "the shutdown request; leaving the platform to the MBC");
                return true;
            }

            return false;
        }


        // ---------------------------------------------------- what is noticed

        private static MachineReading Reading(LatestReply? latest, Timestamp now)
        {
            if (latest == null) return MachineReading.None;

            return new MachineReading(latest.Response.State, !latest.Response.HasFault, latest.Pose, now - latest.Received);
        }

        /// <summary>
        /// Writes each change of the MBC's three latched fault words to events.log.
        /// The service follows the MBC's state and does not act on these words:
        /// the one bit seen on this machine so far, word 1 bit 28 (RTH Battery Low
        /// in CDS7330 Rev C), came up at the end of a park on 2026-11-30, cleared
        /// at READY, and the next engage went normally.
        /// </summary>
        private void NoteFaultWords(LatestReply? latest, Timestamp now)
        {
            if (latest == null) return;

            var reply = latest.Response;
            if (reply.FaultWord1 == _faultWord1 && reply.FaultWord2 == _faultWord2 && reply.FaultWord3 == _faultWord3)
                return;

            _faultWord1 = reply.FaultWord1;
            _faultWord2 = reply.FaultWord2;
            _faultWord3 = reply.FaultWord3;
            _events.Write(now, "mbc", $"MBC fault words {_faultWord1:X8} {_faultWord2:X8} {_faultWord3:X8} in {reply.State}");
        }

        /// <summary>Once a second: socket errors on the MBC's link since the last look, for events.log and the status.</summary>
        private void NoteLinkErrors(Timestamp now)
        {
            if (now - _linkErrorsCheckedAt < LinkErrorsEvery) return;
            _linkErrorsCheckedAt = now;

            int send = _link.SendFailures, receive = _link.ReceiveFailures;
            int newSend = send - _sendFailuresBefore, newReceive = receive - _receiveFailuresBefore;
            _sendFailuresBefore = send;
            _receiveFailuresBefore = receive;

            if (newSend == 0 && newReceive == 0)
            {
                _linkProblem = string.Empty;
                return;
            }

            _linkProblem = $"the link to the MBC failed {newSend} sends and {newReceive} receives in the last second " +
                           $"(last: {_link.LastSocketError})";
            _events.Write(now, "mbc", _linkProblem);
        }

        /// <summary>Everything wrong besides the state, for the status; each new problem goes to events.log once.</summary>
        private string Problems(Timestamp now)
        {
            var telemetry = _telemetry.Problem;
            var events = _events.Problem;

            if (telemetry != null && telemetry != _telemetryProblemNoted)
            {
                _telemetryProblemNoted = telemetry;
                _events.Write(now, "problem", $"telemetry is not being written: {telemetry}");
            }

            if (events != null && events != _eventsProblemNoted)
            {
                _eventsProblemNoted = events;
                Console.Error.WriteLine($"events.log is not being written: {events}");
            }

            if (telemetry == null && events == null && _linkProblem.Length == 0) return string.Empty;

            var parts = new List<string>();
            if (telemetry != null) parts.Add($"telemetry is not being written: {telemetry}");
            if (events != null) parts.Add($"events.log is not being written: {events}");
            if (_linkProblem.Length > 0) parts.Add(_linkProblem);
            return string.Join("; ", parts);
        }


        // ------------------------------------------------------- off the loop

        private void PrepareReturn(Pose6 from)
        {
            Inbound answer;

            try
            {
                var movement = _return.Prepare(from, out string reason);
                answer = movement != null ? Inbound.ForReturn(movement) : Inbound.ReturnNotPrepared(reason);
            }
            catch (Exception failed)
            {
                // The service leaves the park to the MBC when there is no return.
                answer = Inbound.ReturnNotPrepared($"preparing it failed: {failed}");
            }

            _inbox.Enqueue(answer);
        }

        /// <summary>
        /// Waits out the drives' tail after each movement, then measures it from
        /// the replies and tells the client. Off the loop: it runs the platform
        /// model over a few thousand frames.
        /// </summary>
        private void Check()
        {
            foreach (var finished in _toCheck.GetConsumingEnumerable())
            {
                var ready = finished.Ended + MovementCheck.Tail + TimeSpan.FromMilliseconds(100);
                while (_clock.Now < ready && !_disposed) Thread.Sleep(10);
                if (_disposed) return;

                MovementDoneReport report;

                try
                {
                    var poses = _telemetry.Poses(finished.T0, finished.Ended + MovementCheck.Tail);
                    report = MovementCheck.Report(finished, _options.Setup.Model, poses);
                }
                catch (Exception failed)
                {
                    // A check that fails says nothing about the platform: that movement
                    // is reported without numbers, and the daemon goes on.
                    _events.Write(_clock.Now, "check", $"movement {finished.Movement.Id}: check failed: {failed}");
                    report = new MovementDoneReport(finished.Movement.Id, finished.Completed,
                        double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN);
                }

                _clients.Send(report);
                _events.Write(_clock.Now, "check", $"-> {Describe(report)}", report);
            }
        }

        /// <summary>A part of the daemon broke: say so and park, then leave.</summary>
        private void Failed(string where, Exception failure)
        {
            _failure ??= where;
            _events.Write(_clock.Now, "failure", $"{where} failed: {failure}");
            RequestShutdown($"the failure in {where}");
        }

        /// <summary>run.json: what this run was, and the zero of every time in its files.</summary>
        private void WriteRunDescription()
        {
            var run = new JObject
            {
                ["program"] = "Simph.Motion",
                ["build"] = MessageJson.BuildOf(typeof(MotionDaemon)),
                ["protocol"] = MessageJson.Protocol,
                ["startedLocal"] = DateTimeOffset.Now.ToString("o"),
                ["originNs"] = _origin.Nanoseconds,
                ["clock"] = "the machine's performance counter in nanoseconds (Simph.Core.Time.SystemClock), " +
                            "the same in every process on this machine; Unity's timestamps are on it too",
                ["mbc"] = _options.Mbc.ToString(),
                ["simulatedMbc"] = _options.SimulatedMbc,
                ["host"] = _options.Host.ToString(),
                ["clientPort"] = _clients.Port,
                ["statusResponseWord"] = $"0x{_options.StatusResponseWord:X8}",
                ["calibrations"] = new JArray(_options.Setup.Calibrations.Select(c => c.ToString())),
                ["units"] = "translations in metres, rotations in radians; *_s in seconds from originNs, *_us in microseconds",
                ["files"] = new JObject
                {
                    ["sent.csv.gz"] = SentCsv.Header,
                    ["received.csv.gz"] = ReceivedCsv.Header,
                    ["events.log"] = "one JSON object per line: wall, tNs (shared clock), tS (seconds from originNs), kind, text, msg"
                }
            };

            try
            {
                Directory.CreateDirectory(_options.LogFolder);
                File.WriteAllText(Path.Combine(_options.LogFolder, "run.json"), run.ToString(Formatting.Indented));
            }
            catch (Exception failed) when (failed is IOException || failed is UnauthorizedAccessException)
            {
                _events.Write(_origin, "problem", $"run.json not written: {failed.Message}");
            }
        }

        private static string MachineStateName(byte code) =>
            code == StatusReport.NoMachineState ? "no reply" : ((MachineState)code).ToString();

        private static string Describe(Message message)
        {
            switch (message)
            {
                case StartRequest m: return $"Start {m.MovementId} at {m.T0}";
                case PreparedReply m: return $"Prepared {m.MovementId}";
                case StartedReply m: return $"Started {m.MovementId} at {m.T0}";
                case RefusedReply m: return $"Refused {m.Request} {m.MovementId}: {m.Reason}";
                case MovementDoneReport m:
                    return $"MovementDone {m.MovementId}: completed {m.Completed}, platform at 10/50/90% " +
                           $"{m.Platform10Milliseconds:F1}/{m.Platform50Milliseconds:F1}/{m.Platform90Milliseconds:F1} ms, " +
                           $"bend {m.BendMillimetres:F2} mm, end {m.EndErrorMillimetres:F2} mm, model rms {m.ModelRmsMillimetres:F2} mm";
                default: return message.Type.ToString();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Increment(ref _disposeCalls) > 1) return;

            if (!_finishedRunning) DropStream();
            _loopThread.Join(TimeSpan.FromSeconds(5));

            // The checker stops waiting once this is set; joined before anything it uses closes.
            _disposed = true;
            _toCheck.CompleteAdding();
            _checker.Join(TimeSpan.FromSeconds(2));

            _clients.Dispose();
            _telemetry.Dispose();
            _link.Dispose();
            _events.Dispose();
            _dropStream.Dispose();
        }
    }
}
