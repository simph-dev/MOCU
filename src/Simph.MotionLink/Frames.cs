using System.IO;

using Simph.Core.MotionProtocol;

namespace Simph.MotionLink
{
    /// <summary>Reads and writes whole frames of <see cref="MessageCodec"/> on a stream; both ends use it.</summary>
    public static class Frames
    {
        /// <returns>The next message, or null when the other side closed the connection.</returns>
        public static Message Read(Stream stream)
        {
            var prefix = new byte[MessageCodec.LengthPrefixBytes];
            if (!Fill(stream, prefix)) return null;

            var body = new byte[MessageCodec.ReadBodyLength(prefix)];
            if (!Fill(stream, body)) return null;

            return MessageCodec.Decode(body);
        }

        public static void Write(Stream stream, Message message)
        {
            var frame = MessageCodec.Encode(message);
            stream.Write(frame, 0, frame.Length);
        }

        private static bool Fill(Stream stream, byte[] buffer)
        {
            int filled = 0;

            while (filled < buffer.Length)
            {
                int read = stream.Read(buffer, filled, buffer.Length - filled);
                if (read == 0) return false;
                filled += read;
            }

            return true;
        }
    }
}
