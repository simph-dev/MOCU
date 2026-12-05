using System;
using System.IO;
using System.Text;

using Simph.Core.MotionProtocol;

namespace Simph.MotionLink
{
    /// <summary>
    /// Messages on a stream as lines: one JSON object of <see cref="MessageJson"/>,
    /// UTF-8, ended by a newline. Both ends use it. A line can be read in a
    /// terminal, and a capture of the connection is the same text as events.log.
    /// </summary>
    public static class Frames
    {
        /// <summary>Far above any real message; a longer line means the other side is not speaking this protocol.</summary>
        public const int MaxLineBytes = 64 * 1024;

        public static void Write(Stream stream, Message message)
        {
            var bytes = Encoding.UTF8.GetBytes(MessageJson.Encode(message) + "\n");
            stream.Write(bytes, 0, bytes.Length);
        }
    }


    /// <summary>
    /// Reads the lines of one connection. Keeps whatever arrived after the last
    /// whole line for the next call, so it belongs to one stream.
    /// </summary>
    public sealed class FrameReader
    {
        private readonly Stream _stream;
        private readonly byte[] _buffer = new byte[Frames.MaxLineBytes];
        private int _start;
        private int _end;

        public FrameReader(Stream stream)
        {
            _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        }

        /// <returns>The next message, or null when the other side closed the connection.</returns>
        /// <exception cref="FormatException">A line that is not a message, or one too long.</exception>
        public Message Read()
        {
            while (true)
            {
                int newline = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);

                if (newline >= 0)
                {
                    string line = Encoding.UTF8.GetString(_buffer, _start, newline - _start);
                    _start = newline + 1;

                    if (line.Trim().Length == 0) continue;
                    return MessageJson.Decode(line);
                }

                if (_start > 0)
                {
                    Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
                    _end -= _start;
                    _start = 0;
                }

                if (_end == _buffer.Length)
                    throw new FormatException($"a line longer than {Frames.MaxLineBytes} bytes");

                int read = _stream.Read(_buffer, _end, _buffer.Length - _end);
                if (read == 0) return null;
                _end += read;
            }
        }
    }
}
