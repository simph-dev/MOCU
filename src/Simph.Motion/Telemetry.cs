using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading;

using Simph.Core.Time;

using Simph.Moog;

namespace Simph.Motion
{
    /// <summary>
    /// Takes every packet the link records off its queues, so they never grow,
    /// and writes the ones that matter to sent.csv.gz and received.csv.gz, in the
    /// probe's format. Only while the platform is powered (from Engage until it is
    /// parked, and a little after): parked, the stream says nothing new, and
    /// 1.75 GB an hour of it would fill the disk. Gzip cuts the rest six- to
    /// sevenfold (measured on a probe log, 2026-11-29); pandas reads .csv.gz as
    /// it is. Also keeps the last minute of reported poses for the movement check.
    /// </summary>
    public sealed class TelemetryRecorder : IDisposable
    {
        private static readonly TimeSpan KeepRecording = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan KeepPoses = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan Flush = TimeSpan.FromSeconds(1);

        private readonly MachineLink _link;
        private readonly string _folder;
        private readonly IClock _clock;
        private readonly Thread _thread;
        private readonly Queue<PoseSample> _poses = new Queue<PoseSample>();
        private readonly object _posesLock = new object();

        private volatile bool _stopping;
        private long _poweredUntilNanoseconds = long.MinValue;
        private long _origin = long.MinValue;

        private StreamWriter? _sentFile;
        private StreamWriter? _receivedFile;
        private SentCsv? _sentCsv;
        private ReceivedCsv? _receivedCsv;

        public TelemetryRecorder(MachineLink link, string folder, IClock clock)
        {
            _link = link ?? throw new ArgumentNullException(nameof(link));
            _folder = folder ?? throw new ArgumentNullException(nameof(folder));
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));

            _thread = new Thread(Drain) { IsBackground = true, Name = "motion-telemetry" };
            _thread.Start();
        }

        public long SentRows { get; private set; }
        public long ReceivedRows { get; private set; }

        /// <summary>Called by the loop every slot the platform is powered.</summary>
        public void Powered(Timestamp now) =>
            Interlocked.Exchange(ref _poweredUntilNanoseconds, (now + KeepRecording).Nanoseconds);

        /// <summary>The reported poses that arrived between the two times.</summary>
        public List<PoseSample> Poses(Timestamp from, Timestamp to)
        {
            var found = new List<PoseSample>();

            lock (_posesLock)
            {
                foreach (var sample in _poses)
                {
                    if (sample.Received >= from && sample.Received <= to)
                        found.Add(sample);
                }
            }

            return found;
        }

        private void Drain()
        {
            var lastFlush = _clock.Now;

            while (true)
            {
                bool stopping = _stopping;
                long poweredUntil = Interlocked.Read(ref _poweredUntilNanoseconds);

                while (_link.Sent.TryDequeue(out var sent))
                {
                    if (_origin == long.MinValue) _origin = sent.Sent.Nanoseconds;
                    if (sent.Sent.Nanoseconds > poweredUntil) continue;

                    Open();
                    _sentCsv!.Write(sent);
                    SentRows++;
                }

                while (_link.Received.TryDequeue(out var received))
                {
                    if (received.HasFeedback)
                        Remember(new PoseSample(received.Received, received.Feedback));

                    if (_origin == long.MinValue || received.Received.Nanoseconds > poweredUntil) continue;

                    Open();
                    _receivedCsv!.Write(received);
                    ReceivedRows++;
                }

                var now = _clock.Now;
                if (now - lastFlush >= Flush)
                {
                    _sentFile?.Flush();
                    _receivedFile?.Flush();
                    lastFlush = now;
                }

                if (stopping) break;
                Thread.Sleep(20);
            }

            _sentFile?.Dispose();
            _receivedFile?.Dispose();
        }

        private void Remember(PoseSample sample)
        {
            lock (_posesLock)
            {
                _poses.Enqueue(sample);

                while (_poses.Count > 0 && sample.Received - _poses.Peek().Received > KeepPoses)
                    _poses.Dequeue();
            }
        }

        private void Open()
        {
            if (_sentFile != null) return;

            Directory.CreateDirectory(_folder);
            _sentFile = Compressed(Path.Combine(_folder, "sent.csv.gz"));
            _receivedFile = Compressed(Path.Combine(_folder, "received.csv.gz"));
            _sentCsv = new SentCsv(_sentFile, _origin);
            _receivedCsv = new ReceivedCsv(_receivedFile, _origin);
        }

        // Shared for reading, so a run can be looked at while it goes on; the
        // last second may be missing until the next flush.
        private static StreamWriter Compressed(string path) =>
            new StreamWriter(new GZipStream(
                new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read), CompressionLevel.Fastest));

        public void Dispose()
        {
            _stopping = true;
            _thread.Join(TimeSpan.FromSeconds(5));
        }
    }


    /// <summary>
    /// events.log: one line per request, reply, change of state and movement
    /// check, stamped on the shared clock and the wall clock. Written on a
    /// thread of its own so the loop never waits for the disk.
    /// </summary>
    public sealed class EventLog : IDisposable
    {
        private readonly BlockingCollection<string> _lines = new BlockingCollection<string>();
        private readonly Thread _thread;
        private readonly bool _echo;

        public EventLog(string folder, bool echoToConsole)
        {
            Directory.CreateDirectory(folder);
            _echo = echoToConsole;

            var writer = new StreamWriter(Path.Combine(folder, "events.log")) { AutoFlush = true };

            _thread = new Thread(() =>
            {
                using (writer)
                {
                    foreach (var line in _lines.GetConsumingEnumerable())
                    {
                        writer.WriteLine(line);
                        if (_echo) Console.WriteLine(line);
                    }
                }
            })
            { IsBackground = true, Name = "motion-events" };
            _thread.Start();
        }

        public void Write(Timestamp at, string what) =>
            _lines.Add($"{DateTime.Now:HH:mm:ss.fff}  {at.Seconds,14:F6}  {what}");

        public void Dispose()
        {
            _lines.CompleteAdding();
            _thread.Join(TimeSpan.FromSeconds(5));
            _lines.Dispose();
        }
    }
}
