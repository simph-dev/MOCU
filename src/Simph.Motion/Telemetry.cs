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
    /// Takes every packet the link records off its queues and writes all of them to
    /// sent.csv.gz and received.csv.gz, in the probe's format, from the daemon's start
    /// to its end: the developer wants the whole run on disk, parked or not
    /// (2026-12-01). Also keeps the last minute of reported poses for the movement check.
    ///
    /// The loop never waits for the disk. It puts each packet in the link's queue in
    /// memory; this thread takes the queue every 20 ms and compresses what it holds;
    /// once a second the compressed batch goes to Windows in one write, and Windows
    /// puts it on the drive in its own time. A process killed outright loses at most
    /// the last second, and its .gz files lack their last block, so a reader must take
    /// what the file has (see tools/README.md).
    ///
    /// A failing disk does not end the daemon: the platform may be up. Writing stops,
    /// the queues are still emptied so memory does not grow, and <see cref="Problem"/>
    /// says why, for the daemon to report.
    /// </summary>
    public sealed class TelemetryRecorder : IDisposable
    {
        private static readonly TimeSpan KeepPoses = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan FlushEvery = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan DrainEvery = TimeSpan.FromMilliseconds(20);

        // Larger than a second of compressed stream, so the file sees one write per flush.
        private const int FileBufferBytes = 1 << 20;

        private readonly MachineLink _link;
        private readonly string _folder;
        private readonly IClock _clock;
        private readonly long _originNanoseconds;
        private readonly Thread _thread;
        private readonly Queue<PoseSample> _poses = new Queue<PoseSample>();
        private readonly object _posesLock = new object();

        private volatile bool _stopping;
        private volatile string? _problem;

        private StreamWriter? _sentFile;
        private StreamWriter? _receivedFile;
        private SentCsv? _sentCsv;
        private ReceivedCsv? _receivedCsv;

        /// <param name="origin">The zero of the files' time columns, written to run.json too.</param>
        public TelemetryRecorder(MachineLink link, string folder, IClock clock, Timestamp origin)
        {
            _link = link ?? throw new ArgumentNullException(nameof(link));
            _folder = folder ?? throw new ArgumentNullException(nameof(folder));
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
            _originNanoseconds = origin.Nanoseconds;

            _thread = new Thread(Drain) { IsBackground = true, Name = "motion-telemetry" };
            _thread.Start();
        }

        public long SentRows { get; private set; }
        public long ReceivedRows { get; private set; }

        /// <summary>Why the files stopped being written, or null while they are.</summary>
        public string? Problem => _problem;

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
            Guarded(Open);
            var lastFlush = _clock.Now;

            while (true)
            {
                bool stopping = _stopping;

                // A failure part way leaves the rest of the batch in the queues; the
                // next pass takes it without writing.
                Guarded(TakeQueues);

                var now = _clock.Now;
                if (now - lastFlush >= FlushEvery)
                {
                    Guarded(Flush);
                    lastFlush = now;
                }

                if (stopping) break;
                Thread.Sleep(DrainEvery);
            }

            Guarded(Close);
        }

        private void TakeQueues()
        {
            while (_link.Sent.TryDequeue(out var sent))
            {
                if (_sentCsv == null) continue;
                _sentCsv.Write(sent);
                SentRows++;
            }

            while (_link.Received.TryDequeue(out var received))
            {
                if (received.HasFeedback)
                    Remember(new PoseSample(received.Received, received.Feedback));

                if (_receivedCsv == null) continue;
                _receivedCsv.Write(received);
                ReceivedRows++;
            }
        }

        private void Flush()
        {
            _sentFile?.Flush();
            _receivedFile?.Flush();
        }

        /// <summary>Runs a step that writes; the first failure stops all writing for this run.</summary>
        private void Guarded(Action step)
        {
            try
            {
                step();
            }
            catch (Exception failed)
            {
                // Any exception, not only IOException: whatever broke the writing,
                // the daemon keeps the platform, and the reason is reported.
                _problem ??= $"{failed.GetType().Name}: {failed.Message}";
                _sentCsv = null;
                _receivedCsv = null;
                CloseQuietly(_sentFile);
                CloseQuietly(_receivedFile);
                _sentFile = null;
                _receivedFile = null;
            }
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
            Directory.CreateDirectory(_folder);
            _sentFile = Compressed(Path.Combine(_folder, "sent.csv.gz"));
            _receivedFile = Compressed(Path.Combine(_folder, "received.csv.gz"));
            _sentCsv = new SentCsv(_sentFile, _originNanoseconds);
            _receivedCsv = new ReceivedCsv(_receivedFile, _originNanoseconds);
        }

        private void Close()
        {
            _sentFile?.Dispose();
            _receivedFile?.Dispose();
        }

        // Shared for reading, so a run can be looked at while it goes on; the
        // last second may be missing until the next flush.
        private static StreamWriter Compressed(string path) =>
            new StreamWriter(new GZipStream(
                new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, FileBufferBytes),
                CompressionLevel.Fastest));

        private static void CloseQuietly(IDisposable? file)
        {
            try
            {
                file?.Dispose();
            }
            catch (Exception)
            {
                // The disk that failed the write may fail the close too; nothing more to save.
            }
        }

        public void Dispose()
        {
            _stopping = true;
            _thread.Join(TimeSpan.FromSeconds(5));
        }
    }


    /// <summary>
    /// events.log: one line per request, reply, change of state and movement
    /// check, stamped on the shared clock and the wall clock. Written on a
    /// thread of its own so the loop never waits for the disk. A failing disk
    /// stops the file, not the daemon; lines written after Dispose are dropped.
    /// </summary>
    public sealed class EventLog : IDisposable
    {
        private readonly BlockingCollection<string> _lines = new BlockingCollection<string>();
        private readonly Thread _thread;
        private readonly bool _echo;
        private readonly StreamWriter? _writer;
        private volatile string? _problem;

        public EventLog(string folder, bool echoToConsole)
        {
            _echo = echoToConsole;

            try
            {
                Directory.CreateDirectory(folder);
                _writer = new StreamWriter(Path.Combine(folder, "events.log")) { AutoFlush = true };
            }
            catch (Exception failed) when (failed is IOException || failed is UnauthorizedAccessException)
            {
                _problem = $"{failed.GetType().Name}: {failed.Message}";
            }

            _thread = new Thread(WriteOut) { IsBackground = true, Name = "motion-events" };
            _thread.Start();
        }

        /// <summary>Why events.log stopped being written, or null while it is.</summary>
        public string? Problem => _problem;

        public void Write(Timestamp at, string what)
        {
            try
            {
                _lines.Add($"{DateTime.Now:HH:mm:ss.fff}  {at.Seconds,14:F6}  {what}");
            }
            catch (InvalidOperationException)
            {
                // Completed (or disposed): the daemon is past its last line.
            }
        }

        private void WriteOut()
        {
            foreach (var line in _lines.GetConsumingEnumerable())
            {
                if (_writer != null && _problem == null)
                {
                    try
                    {
                        _writer.WriteLine(line);
                    }
                    catch (Exception failed) when (failed is IOException || failed is UnauthorizedAccessException)
                    {
                        _problem = $"{failed.GetType().Name}: {failed.Message}";
                    }
                }

                if (_echo) Console.WriteLine(line);
            }

            try
            {
                _writer?.Dispose();
            }
            catch (IOException)
            {
            }
        }

        public void Dispose()
        {
            _lines.CompleteAdding();
            _thread.Join(TimeSpan.FromSeconds(5));
        }
    }
}
