using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading;

using Simph.Core.Geometry;
using Simph.Core.MotionProtocol;
using Simph.Core.Time;

using Simph.Moog;
using Simph.Moog.Protocol;
using Simph.MotionLink;

namespace Simph.Motion
{
    /// <summary>Where the daemon listens, which MBC it talks to, and where it writes.</summary>
    public sealed class DaemonOptions
    {
        public DaemonOptions(RigSetup setup, IPEndPoint host, IPEndPoint mbc, int clientPort, string logFolder,
            uint statusResponseWord, ServiceTimings? timings = null, bool echoEvents = true,
            ReturnLimits? returnLimits = null, string? telemetryRingName = null)
        {
            Setup = setup;
            Host = host;
            Mbc = mbc;
            ClientPort = clientPort;
            LogFolder = logFolder;
            StatusResponseWord = statusResponseWord;
            Timings = timings ?? new ServiceTimings();
            EchoEvents = echoEvents;
            ReturnLimits = returnLimits ?? new ReturnLimits();
            TelemetryRingName = telemetryRingName ?? TelemetryRing.DefaultName;
        }

        public RigSetup Setup { get; }
        public IPEndPoint Host { get; }
        public IPEndPoint Mbc { get; }

        /// <summary>Loopback TCP port for the client; 0 lets the system pick one.</summary>
        public int ClientPort { get; }

        /// <summary>This run's folder: events.log and, while powered, the telemetry.</summary>
        public string LogFolder { get; }

        public uint StatusResponseWord { get; }
        public ServiceTimings Timings { get; }
        public bool EchoEvents { get; }
        public ReturnLimits ReturnLimits { get; }

        /// <summary>The shared memory the loop writes every slot into, for Unity to read.</summary>
        public string TelemetryRingName { get; }
    }


    /// <summary>
    /// The daemon's parts wired together. The 1 kHz loop runs on a thread of its
    /// own and is the only thread that touches <see cref="MotionService"/>: the
    /// connection, the telemetry and the movement check hand it what they have
    /// through queues and take its output the same way, so nothing they do can
    /// hold up a slot.
    /// </summary>
    public sealed class MotionDaemon : IDisposable
    {
        private static readonly TimeSpan StatusEvery = TimeSpan.FromMilliseconds(100);

        private readonly DaemonOptions _options;
        private readonly IClock _clock = new SystemClock();
        private readonly MotionService _service;
        private readonly MachineLink _link;
        private readonly TelemetryRecorder _telemetry;
        private readonly EventLog _events;
        private readonly ClientListener _clients;
        private readonly ReturnToNeutral _return;
        private readonly TelemetryRingWriter _ring;
        private readonly PacedLoop _loop;
        private readonly Thread _loopThread;
        private readonly Thread _checker;

        private readonly ConcurrentQueue<Inbound> _inbox = new ConcurrentQueue<Inbound>();
        private readonly BlockingCollection<FinishedMovement> _toCheck = new BlockingCollection<FinishedMovement>();
        private readonly CancellationTokenSource _dropStream = new CancellationTokenSource();

        private readonly List<Message> _replies = new List<Message>();
        private readonly List<FinishedMovement> _finished = new List<FinishedMovement>();

        // The fault words last written to events.log; touched by the loop thread only.
        private uint _faultWord1, _faultWord2, _faultWord3;

        private volatile bool _shutdownRequested;
        private volatile bool _finishedRunning;
        private bool _disposed;

        public MotionDaemon(DaemonOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));

            _events = new EventLog(options.LogFolder, options.EchoEvents);
            _service = new MotionService(options.Setup.Neutral, TimeSpan.FromMilliseconds(1), options.Timings);
            _link = new MachineLink(options.Host, options.Mbc, _clock);
            _telemetry = new TelemetryRecorder(_link, options.LogFolder, _clock);

            var preparer = new MovementPreparer(options.Setup.Model, options.Setup.Envelope);
            _return = new ReturnToNeutral(options.Setup.Neutral, preparer, options.ReturnLimits);
            _ring = new TelemetryRingWriter(options.TelemetryRingName, _clock.Now.Nanoseconds);
            _clients = new ClientListener(options.ClientPort, preparer, _inbox.Enqueue, what => _events.Write(_clock.Now, what));

            _loop = new PacedLoop(TimeSpan.FromMilliseconds(1), _clock);
            _loopThread = new Thread(Run) { Name = "motion-loop", Priority = ThreadPriority.Highest };
            _checker = new Thread(Check) { IsBackground = true, Name = "motion-check" };

            _events.Write(_clock.Now, $"daemon up: mbc {options.Mbc}, host {options.Host}, clients on 127.0.0.1:{_clients.Port}, " +
                                      $"telemetry ring {options.TelemetryRingName}");
            _events.Write(_clock.Now, $"process {Environment.ProcessId}: {ProcessJob.Describe()}");
            foreach (var calibration in options.Setup.Calibrations)
                _events.Write(_clock.Now, $"calibration {calibration}");

            _checker.Start();
            _loopThread.Start();
        }

        public int ClientPort => _clients.Port;

        /// <summary>True once the loop has ended: parked after a shutdown, or the stream dropped.</summary>
        public bool HasStopped => _finishedRunning;

        /// <summary>
        /// Parks the platform if it is up, then ends the loop once it is down.
        /// <paramref name="requestedBy"/> goes to events.log, so a run's end can be traced.
        /// </summary>
        public void RequestShutdown(string requestedBy)
        {
            _shutdownRequested = true;
            _inbox.Enqueue(Inbound.Shutdown());
            _events.Write(_clock.Now, $"shutdown requested by {requestedBy}: parking if up, then exiting");
        }

        /// <summary>Ends the stream at once; the MBC parks by itself after its timeout.</summary>
        public void DropStream()
        {
            _events.Write(_clock.Now, "stream dropped; the MBC will park on its own timeout");
            _dropStream.Cancel();
        }

        public void WaitUntilStopped() => _loopThread.Join();

        // The loop's thread is not pinned to a processor (architecture D5 planned it).
        // Measured 2026-11-30 against the fake MBC, 73 000 slots a run: pinned and
        // free loops were late by the same 30-40 us at p99 and under 1 ms at most;
        // in the one pinned run during which Unity compiled, the loop stalled four
        // times for up to 30 ms, stuck on a processor the compiler was using.
        private void Run()
        {
            int lastStatusVersion = -1;
            Timestamp lastStatusAt = default;

            try
            {
                _loop.Run((slot, at) =>
                {
                    while (_inbox.TryDequeue(out var item))
                        Apply(item, at);

                    var latest = _link.Latest;
                    NoteFaultWords(latest, at);

                    var step = _service.Tick(at, Reading(latest, at));
                    _link.Send(slot, at, step.Command, _options.StatusResponseWord, step.Pose);

                    var state = _service.ReportedState;
                    if (state != ServiceState.Ready && state != ServiceState.NoMachine)
                        _telemetry.Powered(at);

                    _ring.Write(Record(at, step.Pose, state, latest));

                    // Tens of milliseconds of compensation and checks: not in the loop.
                    if (_service.TakeReturnRequest(out var from))
                        ThreadPool.QueueUserWorkItem(_ => PrepareReturn(from));

                    _service.DrainReplies(_replies);
                    foreach (var reply in _replies)
                    {
                        _clients.Send(reply);
                        _events.Write(at, $"-> {Describe(reply)}");
                    }
                    _replies.Clear();

                    if (_service.StatusVersion != lastStatusVersion || at - lastStatusAt >= StatusEvery)
                    {
                        var status = _service.Status;
                        _clients.Send(status);

                        if (_service.StatusVersion != lastStatusVersion)
                            _events.Write(at, $"state {status.State}, MBC {MachineStateName(status.MachineStateCode)}: {status.Detail}");

                        lastStatusVersion = _service.StatusVersion;
                        lastStatusAt = at;
                    }

                    _service.DrainFinished(_finished);
                    foreach (var movement in _finished) _toCheck.Add(movement);
                    _finished.Clear();

                    bool done = _shutdownRequested && (state == ServiceState.Ready || state == ServiceState.NoMachine);
                    return !done;
                }, _dropStream.Token);
            }
            finally
            {
                _finishedRunning = true;
                _events.Write(_clock.Now, $"loop ended; {_loop.SlotsDropped} slots dropped; garbage collections " +
                                          $"gen0 {GC.CollectionCount(0)}, gen1 {GC.CollectionCount(1)}, gen2 {GC.CollectionCount(2)}");
            }
        }

        private TelemetryRecord Record(Timestamp slot, Pose6 commanded, ServiceState state, LatestReply? latest)
        {
            if (latest == null)
            {
                return new TelemetryRecord(_ring.NextIndex, slot, commanded, state, StatusReport.NoMachineState,
                    _service.CurrentMovementId, false, default, false, default, 0, 0, 0);
            }

            var reply = latest.Response;

            return new TelemetryRecord(_ring.NextIndex, slot, commanded, state, (byte)reply.State,
                _service.CurrentMovementId, true, latest.Received, latest.Pose.HasValue, latest.Pose ?? default,
                reply.FaultWord1, reply.FaultWord2, reply.FaultWord3);
        }

        private void PrepareReturn(Pose6 from)
        {
            var movement = _return.Prepare(from, out string reason);
            _inbox.Enqueue(movement != null ? Inbound.ForReturn(movement) : Inbound.ReturnNotPrepared(reason));
        }

        private void Apply(Inbound item, Timestamp now)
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
                    _events.Write(now, $"<- Prepare {item.Movement!.Id}: {item.Movement.Plan}");
                    _service.Offer(item.Movement, now);
                    break;

                case Inbound.Kind.Request:
                    if (!(item.Request is Heartbeat)) _events.Write(now, $"<- {Describe(item.Request!)}");
                    _service.Handle(item.Request!, now);
                    break;

                case Inbound.Kind.Return:
                    _events.Write(now, $"return to neutral prepared: {item.Movement!.Plan}");
                    _service.OfferReturn(item.Movement, now);
                    break;

                case Inbound.Kind.ReturnRefused:
                    _events.Write(now, $"return to neutral not prepared: {item.Reason}");
                    _service.ReturnRefused(item.Reason!, now);
                    break;

                case Inbound.Kind.Shutdown:
                    _service.RequestPark("shutdown requested", now);
                    break;
            }
        }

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
        /// at READY, and the next engage went normally. Until now it showed only
        /// in received.csv.gz.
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
            _events.Write(now, $"MBC fault words {_faultWord1:X8} {_faultWord2:X8} {_faultWord3:X8} in {reply.State}");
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
                while (_clock.Now < ready) Thread.Sleep(10);

                MovementDoneReport report;

                try
                {
                    var poses = _telemetry.Poses(finished.T0, finished.Ended + MovementCheck.Tail);
                    report = MovementCheck.Report(finished, _options.Setup.Model, poses);
                }
                catch (Exception failed) when (failed is ArgumentException || failed is ArithmeticException ||
                                               failed is InvalidOperationException)
                {
                    _events.Write(_clock.Now, $"movement {finished.Movement.Id}: check failed: {failed.Message}");
                    report = new MovementDoneReport(finished.Movement.Id, finished.Completed,
                        double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN);
                }

                _clients.Send(report);
                _events.Write(_clock.Now, $"-> {Describe(report)}");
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
            if (_disposed) return;
            _disposed = true;

            if (!_finishedRunning) DropStream();
            _loopThread.Join(TimeSpan.FromSeconds(5));

            _toCheck.CompleteAdding();
            _checker.Join(TimeSpan.FromSeconds(2));
            _clients.Dispose();
            _ring.Dispose();
            _telemetry.Dispose();
            _link.Dispose();
            _events.Dispose();
            _dropStream.Dispose();
        }
    }
}
