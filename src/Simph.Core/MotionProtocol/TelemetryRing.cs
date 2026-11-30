using System;
using System.Buffers.Binary;

using Simph.Core.Geometry;
using Simph.Core.Time;

namespace Simph.Core.MotionProtocol
{
    /// <summary>
    /// One slot of the daemon's 1 kHz loop, as Unity reads it from the telemetry
    /// ring: what was sent to the MBC, what the MBC last said, and what the
    /// daemon was doing.
    /// </summary>
    public readonly struct TelemetryRecord
    {
        public TelemetryRecord(long index, Timestamp slot, Pose6 commanded, ServiceState state,
            byte machineStateCode, int movementId, bool hasReply, Timestamp replyReceived,
            bool hasReportedPose, Pose6 reported, uint faultWord1, uint faultWord2, uint faultWord3)
        {
            Index = index;
            Slot = slot;
            Commanded = commanded;
            State = state;
            MachineStateCode = machineStateCode;
            MovementId = movementId;
            HasReply = hasReply;
            ReplyReceived = replyReceived;
            HasReportedPose = hasReportedPose;
            Reported = reported;
            FaultWord1 = faultWord1;
            FaultWord2 = faultWord2;
            FaultWord3 = faultWord3;
        }

        /// <summary>Counts the daemon's slots from 0; one apart from the previous record unless records were lost.</summary>
        public long Index { get; }

        /// <summary>The slot on the loop's grid this command was due at.</summary>
        public Timestamp Slot { get; }

        /// <summary>The pose sent to the MBC in this slot (compensated, so ahead of the plan).</summary>
        public Pose6 Commanded { get; }

        public ServiceState State { get; }

        /// <summary>The MBC's own state code, <see cref="StatusReport.NoMachineState"/> before any reply.</summary>
        public byte MachineStateCode { get; }

        /// <summary>The client's movement under way; 0 when none, and during the daemon's own return to neutral.</summary>
        public int MovementId { get; }

        public bool HasReply { get; }

        /// <summary>When the MBC's latest reply arrived.</summary>
        public Timestamp ReplyReceived { get; }

        public bool HasReportedPose { get; }

        /// <summary>The pose in the MBC's latest reply: where the platform is.</summary>
        public Pose6 Reported { get; }

        public uint FaultWord1 { get; }
        public uint FaultWord2 { get; }
        public uint FaultWord3 { get; }
    }


    /// <summary>
    /// The layout of the telemetry ring: shared memory that the daemon writes one
    /// record into every slot and Unity drains once per frame (architecture D4).
    /// One writer, any number of readers, nobody waits for anybody.
    ///
    /// A 64-byte header, then <see cref="Capacity"/> records of
    /// <see cref="RecordBytes"/> bytes; record i lives at i modulo the capacity.
    /// All fields little-endian; a pose is six doubles in the order surge, sway,
    /// heave, roll, pitch, yaw, as in <see cref="MessageCodec"/>.
    ///
    /// How a record is written, so that a reader never takes a half-written one:
    /// its first 8 bytes (the sequence) are set to 0, then the rest is written,
    /// then the sequence is set to index + 1, and last the header's write count
    /// to index + 1. A reader takes a record only if its sequence is index + 1
    /// both before and after it copies the record out.
    /// </summary>
    public static class TelemetryRing
    {
        /// <summary>The name of the shared memory, in the user's session.</summary>
        public const string DefaultName = "Simph.Motion.Telemetry";

        /// <summary>"SMTR" as it appears in memory.</summary>
        public const uint Magic = 0x52544D53;

        public const int Version = 1;
        public const int HeaderBytes = 64;
        public const int RecordBytes = 144;

        /// <summary>65.5 s at 1 kHz, 9.4 MB: a stalled Unity loses records only after a minute.</summary>
        public const int Capacity = 65536;

        public const long TotalBytes = HeaderBytes + (long)RecordBytes * Capacity;

        // Header fields.
        public const int MagicOffset = 0;
        public const int VersionOffset = 4;
        public const int HeaderBytesOffset = 8;
        public const int RecordBytesOffset = 12;
        public const int CapacityOffset = 16;
        public const int InstanceOffset = 24;
        public const int WriteCountOffset = 32;

        // Record fields. The sequence is index + 1, so it doubles as the index.
        public const int SequenceOffset = 0;
        private const int SlotOffset = 8;
        private const int CommandedOffset = 16;
        private const int ReplyReceivedOffset = 64;
        private const int ReportedOffset = 72;
        private const int FaultWord1Offset = 120;
        private const int FaultWord2Offset = 124;
        private const int FaultWord3Offset = 128;
        private const int MovementIdOffset = 132;
        private const int StateOffset = 136;
        private const int MachineStateOffset = 137;
        private const int FlagsOffset = 138;

        private const byte HasReplyFlag = 1;
        private const byte HasReportedPoseFlag = 2;

        /// <summary>Where record <paramref name="index"/> starts, from the start of the ring.</summary>
        public static long RecordOffset(long index) => HeaderBytes + (index % Capacity) * RecordBytes;

        /// <summary>The header of a fresh ring; <paramref name="instance"/> tells readers a new daemon has started.</summary>
        public static void WriteHeader(Span<byte> header, long instance)
        {
            if (header.Length < HeaderBytes) throw new ArgumentException("The header is 64 bytes.", nameof(header));

            header.Slice(0, HeaderBytes).Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(MagicOffset), Magic);
            BinaryPrimitives.WriteInt32LittleEndian(header.Slice(VersionOffset), Version);
            BinaryPrimitives.WriteInt32LittleEndian(header.Slice(HeaderBytesOffset), HeaderBytes);
            BinaryPrimitives.WriteInt32LittleEndian(header.Slice(RecordBytesOffset), RecordBytes);
            BinaryPrimitives.WriteInt32LittleEndian(header.Slice(CapacityOffset), Capacity);
            BinaryPrimitives.WriteInt64LittleEndian(header.Slice(InstanceOffset), instance);
        }

        /// <summary>Null when the header is one this side can read; otherwise why not.</summary>
        public static string CheckHeader(ReadOnlySpan<byte> header)
        {
            if (header.Length < HeaderBytes) return "the ring is shorter than its header";

            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(MagicOffset));
            int version = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(VersionOffset));
            int headerBytes = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(HeaderBytesOffset));
            int recordBytes = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(RecordBytesOffset));
            int capacity = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(CapacityOffset));

            if (magic != Magic) return $"not a telemetry ring (magic {magic:X8})";
            if (version != Version) return $"ring version {version}; this side reads {Version}";
            if (headerBytes != HeaderBytes || recordBytes != RecordBytes || capacity != Capacity)
                return $"ring of {capacity} x {recordBytes} B after {headerBytes} B; this side expects {Capacity} x {RecordBytes} after {HeaderBytes}";

            return null;
        }

        /// <summary>
        /// The whole record, sequence included as index + 1. The writer copies all
        /// but the first 8 bytes first and the sequence last.
        /// </summary>
        public static void WriteRecord(Span<byte> destination, in TelemetryRecord record)
        {
            if (destination.Length < RecordBytes) throw new ArgumentException("A record is 144 bytes.", nameof(destination));

            destination.Slice(0, RecordBytes).Clear();
            BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(SequenceOffset), record.Index + 1);
            BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(SlotOffset), record.Slot.Nanoseconds);
            WritePose(destination.Slice(CommandedOffset), record.Commanded);
            BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(ReplyReceivedOffset), record.ReplyReceived.Nanoseconds);
            WritePose(destination.Slice(ReportedOffset), record.Reported);
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(FaultWord1Offset), record.FaultWord1);
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(FaultWord2Offset), record.FaultWord2);
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(FaultWord3Offset), record.FaultWord3);
            BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(MovementIdOffset), record.MovementId);
            destination[StateOffset] = (byte)record.State;
            destination[MachineStateOffset] = record.MachineStateCode;
            destination[FlagsOffset] = (byte)((record.HasReply ? HasReplyFlag : 0) | (record.HasReportedPose ? HasReportedPoseFlag : 0));
        }

        public static TelemetryRecord ReadRecord(ReadOnlySpan<byte> source)
        {
            if (source.Length < RecordBytes) throw new ArgumentException("A record is 144 bytes.", nameof(source));

            return new TelemetryRecord(
                ReadSequence(source) - 1,
                new Timestamp(BinaryPrimitives.ReadInt64LittleEndian(source.Slice(SlotOffset))),
                ReadPose(source.Slice(CommandedOffset)),
                (ServiceState)source[StateOffset],
                source[MachineStateOffset],
                BinaryPrimitives.ReadInt32LittleEndian(source.Slice(MovementIdOffset)),
                (source[FlagsOffset] & HasReplyFlag) != 0,
                new Timestamp(BinaryPrimitives.ReadInt64LittleEndian(source.Slice(ReplyReceivedOffset))),
                (source[FlagsOffset] & HasReportedPoseFlag) != 0,
                ReadPose(source.Slice(ReportedOffset)),
                BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(FaultWord1Offset)),
                BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(FaultWord2Offset)),
                BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(FaultWord3Offset)));
        }

        public static long ReadSequence(ReadOnlySpan<byte> record) =>
            BinaryPrimitives.ReadInt64LittleEndian(record.Slice(SequenceOffset));

        private static void WritePose(Span<byte> destination, Pose6 pose)
        {
            WriteDouble(destination.Slice(0), pose.Surge);
            WriteDouble(destination.Slice(8), pose.Sway);
            WriteDouble(destination.Slice(16), pose.Heave);
            WriteDouble(destination.Slice(24), pose.Roll);
            WriteDouble(destination.Slice(32), pose.Pitch);
            WriteDouble(destination.Slice(40), pose.Yaw);
        }

        private static Pose6 ReadPose(ReadOnlySpan<byte> source) =>
            new Pose6(roll: ReadDouble(source.Slice(24)), pitch: ReadDouble(source.Slice(32)), yaw: ReadDouble(source.Slice(40)),
                surge: ReadDouble(source.Slice(0)), sway: ReadDouble(source.Slice(8)), heave: ReadDouble(source.Slice(16)));

        // BinaryPrimitives has no double in netstandard2.1.
        private static void WriteDouble(Span<byte> destination, double value) =>
            BinaryPrimitives.WriteInt64LittleEndian(destination, BitConverter.DoubleToInt64Bits(value));

        private static double ReadDouble(ReadOnlySpan<byte> source) =>
            BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(source));
    }
}
