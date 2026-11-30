using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Threading;

using Simph.Core.MotionProtocol;

namespace Simph.MotionLink
{
    /// <summary>
    /// The daemon's end of the telemetry ring: one record per slot of its loop.
    /// Allocates nothing per record. The order of the writes is the one
    /// <see cref="TelemetryRing"/> describes, with a full barrier between them so
    /// that neither the compiler nor the processor can swap them.
    /// </summary>
    public sealed class TelemetryRingWriter : IDisposable
    {
        private readonly MemoryMappedFile _map;
        private readonly MemoryMappedViewAccessor _view;
        private readonly byte[] _record = new byte[TelemetryRing.RecordBytes];
        private long _next;

        /// <param name="instance">Tells readers a new daemon has started; the daemon passes its start time.</param>
        public TelemetryRingWriter(string name, long instance)
        {
            // CreateOrOpen, not CreateNew: a reader still holding the ring of an
            // earlier daemon keeps it alive, and this daemon takes it over. The
            // fresh header (write count 0, a new instance) tells the reader so.
            _map = MemoryMappedFile.CreateOrOpen(name, TelemetryRing.TotalBytes, MemoryMappedFileAccess.ReadWrite);
            _view = _map.CreateViewAccessor(0, TelemetryRing.TotalBytes, MemoryMappedFileAccess.ReadWrite);

            var header = new byte[TelemetryRing.HeaderBytes];
            TelemetryRing.WriteHeader(header, instance);
            _view.WriteArray(0, header, 0, header.Length);
            Thread.MemoryBarrier();
        }

        /// <summary>The index the next record must carry: records are numbered 0, 1, 2 ... with no gaps.</summary>
        public long NextIndex => _next;

        public void Write(in TelemetryRecord record)
        {
            if (record.Index != _next)
                throw new ArgumentException($"Record {record.Index} written where {_next} was due.", nameof(record));

            TelemetryRing.WriteRecord(_record, record);
            long offset = TelemetryRing.RecordOffset(record.Index);

            _view.Write(offset + TelemetryRing.SequenceOffset, 0L);
            Thread.MemoryBarrier();
            _view.WriteArray(offset + 8, _record, 8, TelemetryRing.RecordBytes - 8);
            Thread.MemoryBarrier();
            _view.Write(offset + TelemetryRing.SequenceOffset, record.Index + 1);
            Thread.MemoryBarrier();
            _view.Write(TelemetryRing.WriteCountOffset, record.Index + 1);

            _next++;
        }

        public void Dispose()
        {
            _view.Dispose();
            _map.Dispose();
        }
    }


    /// <summary>
    /// Unity's end of the telemetry ring: <see cref="ReadNew"/> once per frame
    /// hands over every record the daemon has written since the last call.
    /// Records written before the reader opened, or before a daemon restart, are
    /// not handed over. Not thread-safe: one reader per thread.
    /// </summary>
    public sealed class TelemetryRingReader : IDisposable
    {
        private readonly MemoryMappedFile _map;
        private readonly MemoryMappedViewAccessor _view;
        private readonly byte[] _record = new byte[TelemetryRing.RecordBytes];
        private long _instance;
        private long _next;

        private TelemetryRingReader(MemoryMappedFile map, MemoryMappedViewAccessor view)
        {
            _map = map;
            _view = view;
            _instance = view.ReadInt64(TelemetryRing.InstanceOffset);
            _next = view.ReadInt64(TelemetryRing.WriteCountOffset);
        }

        /// <summary>Records overwritten before they could be read: Unity fell more than a minute behind, or a read raced the writer.</summary>
        public long Lost { get; private set; }

        /// <summary>True once the daemon that writes the ring has been replaced by another since the last read.</summary>
        public bool DaemonRestarted { get; private set; }

        /// <returns>The reader, or null with <paramref name="reason"/> when there is no ring to read (no daemon running) or it is of another version.</returns>
        public static TelemetryRingReader TryOpen(string name, out string reason)
        {
            MemoryMappedFile map;

            try
            {
                map = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read);
            }
            catch (FileNotFoundException)
            {
                reason = $"no telemetry ring named {name}: the motion daemon is not running";
                return null;
            }

            var view = map.CreateViewAccessor(0, TelemetryRing.TotalBytes, MemoryMappedFileAccess.Read);
            var header = new byte[TelemetryRing.HeaderBytes];
            view.ReadArray(0, header, 0, header.Length);

            reason = TelemetryRing.CheckHeader(header);
            if (reason != null)
            {
                view.Dispose();
                map.Dispose();
                return null;
            }

            return new TelemetryRingReader(map, view);
        }

        /// <summary>Appends the records written since the last call to <paramref name="into"/>; returns how many.</summary>
        public int ReadNew(List<TelemetryRecord> into)
        {
            long instance = _view.ReadInt64(TelemetryRing.InstanceOffset);
            long written = _view.ReadInt64(TelemetryRing.WriteCountOffset);
            Thread.MemoryBarrier();

            DaemonRestarted = false;

            // A new daemon has taken the ring over: what it writes from now on is news.
            if (instance != _instance || written < _next)
            {
                _instance = instance;
                _next = written;
                DaemonRestarted = true;
                return 0;
            }

            if (written - _next > TelemetryRing.Capacity)
            {
                Lost += written - TelemetryRing.Capacity - _next;
                _next = written - TelemetryRing.Capacity;
            }

            int count = 0;

            for (; _next < written; _next++)
            {
                long offset = TelemetryRing.RecordOffset(_next);
                long expected = _next + 1;

                long before = _view.ReadInt64(offset + TelemetryRing.SequenceOffset);
                Thread.MemoryBarrier();
                _view.ReadArray(offset, _record, 0, TelemetryRing.RecordBytes);
                Thread.MemoryBarrier();
                long after = _view.ReadInt64(offset + TelemetryRing.SequenceOffset);

                // The writer has come round and is overwriting it, or already has.
                if (before != expected || after != expected || TelemetryRing.ReadSequence(_record) != expected)
                {
                    Lost++;
                    continue;
                }

                into.Add(TelemetryRing.ReadRecord(_record));
                count++;
            }

            return count;
        }

        public void Dispose()
        {
            _view.Dispose();
            _map.Dispose();
        }
    }
}
