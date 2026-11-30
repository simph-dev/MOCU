using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

using Simph.Core.Geometry;
using Simph.Core.Time;

namespace Simph.Core.MotionProtocol
{
    /// <summary>
    /// Turns messages into frames and back. A frame is a 4-byte length, then the
    /// body: protocol version (2 bytes), message type (2 bytes) and the fields in
    /// the order the message's constructor takes them, all little-endian. A pose
    /// is six doubles in the order surge, sway, heave, roll, pitch, yaw; a time is
    /// the shared clock in nanoseconds; a duration is TimeSpan ticks; a string is
    /// a 2-byte length and UTF-8.
    ///
    /// Written out by hand rather than with a serializer because both the daemon
    /// and Unity compile this file, and Unity has no JSON library that works with
    /// these types without an extra package. A body that does not read exactly to
    /// its end is refused rather than half-read.
    /// </summary>
    public static class MessageCodec
    {
        public const ushort Version = 1;
        public const int LengthPrefixBytes = 4;

        /// <summary>Far above any real message; a larger length means the stream is out of step.</summary>
        public const int MaxBodyBytes = 64 * 1024;

        /// <summary>The whole frame, length prefix included, ready to write to the socket.</summary>
        public static byte[] Encode(Message message)
        {
            if (message == null) throw new ArgumentNullException(nameof(message));

            var body = new Writer();
            body.UInt16(Version);
            body.UInt16((ushort)message.Type);

            switch (message)
            {
                case EngageRequest _:
                case ParkRequest _:
                case StopRequest _:
                case Heartbeat _:
                    break;

                case PrepareRequest m:
                    body.Int32(m.MovementId);
                    body.Pose(m.From);
                    body.Pose(m.To);
                    body.Int64(m.Duration.Ticks);
                    body.Double(m.ProfileSigmas);
                    break;

                case StartRequest m:
                    body.Int32(m.MovementId);
                    body.Int64(m.T0.Nanoseconds);
                    break;

                case StatusReport m:
                    body.Byte((byte)m.State);
                    body.Byte(m.MachineStateCode);
                    body.Pose(m.Pose);
                    body.Int32(m.PreparedMovementId);
                    body.Int32(m.CurrentMovementId);
                    body.Text(m.Detail);
                    break;

                case PreparedReply m:
                    body.Int32(m.MovementId);
                    break;

                case StartedReply m:
                    body.Int32(m.MovementId);
                    body.Int64(m.T0.Nanoseconds);
                    break;

                case RefusedReply m:
                    body.UInt16((ushort)m.Request);
                    body.Int32(m.MovementId);
                    body.Text(m.Reason);
                    break;

                case MovementDoneReport m:
                    body.Int32(m.MovementId);
                    body.Byte(m.Completed ? (byte)1 : (byte)0);
                    body.Double(m.Platform10Milliseconds);
                    body.Double(m.Platform50Milliseconds);
                    body.Double(m.Platform90Milliseconds);
                    body.Double(m.BendMillimetres);
                    body.Double(m.EndErrorMillimetres);
                    body.Double(m.ModelRmsMillimetres);
                    break;

                default:
                    throw new ArgumentException($"No encoding for {message.GetType().Name}.", nameof(message));
            }

            var bytes = body.ToArray();
            var frame = new byte[LengthPrefixBytes + bytes.Length];
            BinaryPrimitives.WriteInt32LittleEndian(frame, bytes.Length);
            Array.Copy(bytes, 0, frame, LengthPrefixBytes, bytes.Length);
            return frame;
        }

        /// <summary>The body length a frame's prefix announces, checked against <see cref="MaxBodyBytes"/>.</summary>
        public static int ReadBodyLength(ReadOnlySpan<byte> prefix)
        {
            if (prefix.Length < LengthPrefixBytes)
                throw new FormatException("A frame starts with a 4-byte length.");

            int length = BinaryPrimitives.ReadInt32LittleEndian(prefix);

            if (length < 4 || length > MaxBodyBytes)
                throw new FormatException($"A frame body of {length} bytes; expected 4 to {MaxBodyBytes}.");

            return length;
        }

        /// <summary>The message in a frame's body (the bytes after the length prefix).</summary>
        public static Message Decode(ReadOnlySpan<byte> body)
        {
            var reader = new Reader(body);

            ushort version = reader.UInt16();
            if (version != Version)
                throw new FormatException($"Protocol version {version}; this side speaks {Version}.");

            var type = (MessageType)reader.UInt16();

            try
            {
                var message = Read(type, ref reader);
                reader.ExpectEnd(type);
                return message;
            }
            catch (ArgumentException invalid)
            {
                // A field the message's constructor refuses, such as movement id 0.
                throw new FormatException($"{type}: {invalid.Message}", invalid);
            }
        }

        private static Message Read(MessageType type, ref Reader reader)
        {
            Message message;

            switch (type)
            {
                case MessageType.Engage: message = new EngageRequest(); break;
                case MessageType.Park: message = new ParkRequest(); break;
                case MessageType.Stop: message = new StopRequest(); break;
                case MessageType.Heartbeat: message = new Heartbeat(); break;

                case MessageType.Prepare:
                    message = new PrepareRequest(reader.Int32(), reader.Pose(), reader.Pose(),
                        TimeSpan.FromTicks(reader.Int64()), reader.Double());
                    break;

                case MessageType.Start:
                    message = new StartRequest(reader.Int32(), new Timestamp(reader.Int64()));
                    break;

                case MessageType.Status:
                    message = new StatusReport((ServiceState)reader.Byte(), reader.Byte(), reader.Pose(),
                        reader.Int32(), reader.Int32(), reader.Text());
                    break;

                case MessageType.Prepared:
                    message = new PreparedReply(reader.Int32());
                    break;

                case MessageType.Started:
                    message = new StartedReply(reader.Int32(), new Timestamp(reader.Int64()));
                    break;

                case MessageType.Refused:
                    message = new RefusedReply((MessageType)reader.UInt16(), reader.Int32(), reader.Text());
                    break;

                case MessageType.MovementDone:
                    message = new MovementDoneReport(reader.Int32(), reader.Byte() != 0,
                        reader.Double(), reader.Double(), reader.Double(),
                        reader.Double(), reader.Double(), reader.Double());
                    break;

                default:
                    throw new FormatException($"Unknown message type {(ushort)type}.");
            }

            return message;
        }


        private sealed class Writer
        {
            private readonly List<byte> _bytes = new List<byte>(128);
            private readonly byte[] _scratch = new byte[8];

            public void Byte(byte value) => _bytes.Add(value);

            public void UInt16(ushort value)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(_scratch, value);
                Append(2);
            }

            public void Int32(int value)
            {
                BinaryPrimitives.WriteInt32LittleEndian(_scratch, value);
                Append(4);
            }

            public void Int64(long value)
            {
                BinaryPrimitives.WriteInt64LittleEndian(_scratch, value);
                Append(8);
            }

            // BinaryPrimitives has no double in netstandard2.1, which Unity compiles against.
            public void Double(double value) => Int64(BitConverter.DoubleToInt64Bits(value));

            public void Pose(Pose6 pose)
            {
                Double(pose.Surge);
                Double(pose.Sway);
                Double(pose.Heave);
                Double(pose.Roll);
                Double(pose.Pitch);
                Double(pose.Yaw);
            }

            public void Text(string value)
            {
                var utf8 = Encoding.UTF8.GetBytes(value);
                if (utf8.Length > ushort.MaxValue)
                    throw new ArgumentException("A string longer than 65535 bytes.", nameof(value));

                UInt16((ushort)utf8.Length);
                _bytes.AddRange(utf8);
            }

            public byte[] ToArray() => _bytes.ToArray();

            private void Append(int count)
            {
                for (int i = 0; i < count; i++)
                    _bytes.Add(_scratch[i]);
            }
        }


        private ref struct Reader
        {
            private readonly ReadOnlySpan<byte> _body;
            private int _position;

            public Reader(ReadOnlySpan<byte> body)
            {
                _body = body;
                _position = 0;
            }

            public byte Byte() => Take(1)[0];
            public ushort UInt16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
            public int Int32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
            public long Int64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));
            public double Double() => BitConverter.Int64BitsToDouble(Int64());

            public Pose6 Pose()
            {
                double surge = Double(), sway = Double(), heave = Double();
                double roll = Double(), pitch = Double(), yaw = Double();
                return new Pose6(roll, pitch, yaw, surge, sway, heave);
            }

            public string Text()
            {
                int length = UInt16();
                return Encoding.UTF8.GetString(Take(length));
            }

            public void ExpectEnd(MessageType type)
            {
                if (_position != _body.Length)
                    throw new FormatException($"{type} has {_body.Length - _position} bytes left over.");
            }

            private ReadOnlySpan<byte> Take(int count)
            {
                if (_position + count > _body.Length)
                    throw new FormatException("The message ends before its last field.");

                var slice = _body.Slice(_position, count);
                _position += count;
                return slice;
            }
        }
    }
}
