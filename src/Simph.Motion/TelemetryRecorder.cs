using System;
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
    /// (2026-12-01). Also keeps the last minute of reported poses and the last seconds
    /// of commands for the movement check.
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
    /// says why, for the daemon to report. The same happens, with the files closed
    /// properly, once the drive is down to the free space the rig setup allows
    /// (5 GB unless it says otherwise): a full system drive would stop more than this.
    /// </summary>
    public sealed class TelemetryRecorder : IDisposable
    {
        private static readonly TimeSpan KeepPoses = TimeSpan.FromSeconds(60);

        // The check reads only the commands of a movement's tail, about 0.6 s after it ends.
        private static readonly TimeSpan KeepCommands = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan FlushEvery = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan DrainEvery = TimeSpan.FromMilliseconds(20);

        // Half a megabyte of stream at most between two looks: nothing next to gigabytes.
        private static readonly TimeSpan FreeSpaceEvery = TimeSpan.FromSeconds(5);

        // Larger than a second of compressed stream, so the file sees one write per flush.
        private const int FileBufferBytes = 1 << 20;

        private readonly MachineLink _link;
        private readonly string _folder;
        private readonly IClock _clock;
        private readonly long _originNanoseconds;
        private readonly double _stopBelowFreeGigabytes;
        private readonly Thread _thread;
        private readonly Queue<PoseSample> _poses = new Queue<PoseSample>();
        private readonly Queue<SentRecord> _commands = new Queue<SentRecord>();
        private readonly object _keptLock = new object();

        private volatile bool _stopping;
        private volatile string? _problem;

        private StreamWriter? _sentFile;
        private StreamWriter? _receivedFile;
        private SentCsv? _sentCsv;
        private ReceivedCsv? _receivedCsv;

        /// <param name="origin">The zero of the files' time columns, written to run.json too.</param>
        /// <param name="stopBelowFreeGigabytes">Writing stops once the drive has this much free space or less.</param>
        public TelemetryRecorder(MachineLink link, string folder, IClock clock, Timestamp origin, double stopBelowFreeGigabytes)
        {
            _link = link ?? throw new ArgumentNullException(nameof(link));
            _folder = folder ?? throw new ArgumentNullException(nameof(folder));
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
            _originNanoseconds = origin.Nanoseconds;
            _stopBelowFreeGigabytes = stopBelowFreeGigabytes;

            _thread = new Thread(Drain) { IsBackground = true, Name = "motion-telemetry" };
            _thread.Start();
        }


        /// <summary>Why the files stopped being written, or null while they are.</summary>
        public string? Problem => _problem;

        /// <summary>The reported poses that arrived between the two times.</summary>
        public List<PoseSample> Poses(Timestamp from, Timestamp to)
        {
            var found = new List<PoseSample>();

            lock (_keptLock)
            {
                foreach (var sample in _poses)
                {
                    if (sample.Received >= from && sample.Received <= to)
                        found.Add(sample);
                }
            }

            return found;
        }

        /// <summary>The commands that were due between the two times.</summary>
        public List<SentRecord> Commands(Timestamp from, Timestamp to)
        {
            var found = new List<SentRecord>();

            lock (_keptLock)
            {
                foreach (var command in _commands)
                {
                    if (command.Due >= from && command.Due <= to)
                        found.Add(command);
                }
            }

            return found;
        }

        private void Drain()
        {
            try
            {
                DrainAndWrite();
            }
            catch (Exception failed)
            {
                // Past Guarded: a fault of this class rather than of the disk. Writing
                // stops; the queues are still emptied, so memory does not grow, and the
                // poses for the movement check are still kept.
                _problem ??= $"{failed.GetType().Name}: {failed.Message}";
                CloseQuietly(_sentFile);
                CloseQuietly(_receivedFile);
                _sentCsv = null;
                _receivedCsv = null;
                _sentFile = null;
                _receivedFile = null;
                KeepEmptying();
            }
        }

        private void KeepEmptying()
        {
            while (true)
            {
                bool stopping = _stopping;

                try
                {
                    TakeQueues();
                }
                catch (Exception)
                {
                    // Already reported; nothing is written any more.
                }

                if (stopping) return;
                Thread.Sleep(DrainEvery);
            }
        }

        private void DrainAndWrite()
        {
            if (EnoughFreeSpace()) Guarded(Open);
            var lastFlush = _clock.Now;
            var lastSpaceCheck = _clock.Now;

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

                if (_sentFile != null && now - lastSpaceCheck >= FreeSpaceEvery)
                {
                    lastSpaceCheck = now;
                    if (!EnoughFreeSpace()) Guarded(Close);
                }

                if (stopping) break;
                Thread.Sleep(DrainEvery);
            }

            Guarded(Close);
        }

        /// <summary>False, with the reason in <see cref="Problem"/>, once the log drive is down to the limit.</summary>
        private bool EnoughFreeSpace()
        {
            double freeGigabytes;

            try
            {
                var root = Path.GetPathRoot(Path.GetFullPath(_folder));
                freeGigabytes = new DriveInfo(root!).AvailableFreeSpace / 1e9;
            }
            catch (Exception)
            {
                // A drive that cannot be asked (a network share): write, and let a
                // full disk show as a failed write.
                return true;
            }

            if (freeGigabytes > _stopBelowFreeGigabytes) return true;

            _problem ??= $"stopped at {freeGigabytes:F1} GB free on the log drive, the limit being " +
                         $"{_stopBelowFreeGigabytes:F1} GB (logs.stopBelowFreeGigabytes in rig-setup.json)";
            return false;
        }

        private void TakeQueues()
        {
            while (_link.Sent.TryDequeue(out var sent))
            {
                Remember(sent);

                if (_sentCsv == null) continue;
                _sentCsv.Write(sent);
            }

            while (_link.Received.TryDequeue(out var received))
            {
                if (received.HasFeedback)
                    Remember(new PoseSample(received.Received, received.Feedback));

                if (_receivedCsv == null) continue;
                _receivedCsv.Write(received);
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
            lock (_keptLock)
            {
                _poses.Enqueue(sample);

                while (_poses.Count > 0 && sample.Received - _poses.Peek().Received > KeepPoses)
                    _poses.Dequeue();
            }
        }

        private void Remember(SentRecord command)
        {
            lock (_keptLock)
            {
                _commands.Enqueue(command);

                while (_commands.Count > 0 && command.Due - _commands.Peek().Due > KeepCommands)
                    _commands.Dequeue();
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

        /// <summary>Ends both files properly; what arrives after is taken off the queues and not written.</summary>
        private void Close()
        {
            _sentCsv = null;
            _receivedCsv = null;
            _sentFile?.Dispose();
            _receivedFile?.Dispose();
            _sentFile = null;
            _receivedFile = null;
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
}
