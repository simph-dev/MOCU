using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using Simph.Core.MotionProtocol;
using Simph.Core.Time;

using Simph.MotionLink;

namespace Simph.Motion
{
    /// <summary>
    /// events.log: one JSON object per line for every request, reply, change of
    /// state, movement check and anything else the daemon decides or notices. Each
    /// line has the wall clock, the shared clock in nanoseconds, the seconds from
    /// the run's origin (the time base of the .csv.gz files), a kind, the words, and
    /// for a message the same object that went over the wire. pandas reads it with
    /// read_json(lines=True).
    ///
    /// The loop hands over an immutable entry and never waits: the JSON is built and
    /// written on a thread of its own. A failing disk stops the file, not the daemon;
    /// lines written after Dispose are dropped. Nothing about one entry may end that
    /// thread: an exception there used to end the whole process, stream and all, with
    /// the platform up (Fable's M3, 2026-12-07).
    /// </summary>
    public sealed class EventLog : IDisposable
    {
        private readonly BlockingCollection<Entry> _entries = new BlockingCollection<Entry>();
        private readonly Thread _thread;
        private readonly bool _echo;
        private readonly long _originNanoseconds;
        private readonly StreamWriter? _writer;
        private readonly object _writeLock = new object();
        private volatile string? _problem;

        public EventLog(string folder, bool echoToConsole, Timestamp origin)
        {
            _echo = echoToConsole;
            _originNanoseconds = origin.Nanoseconds;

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

        /// <param name="kind">daemon, client, request, reply, state, mbc, check, problem, failure or shutdown.</param>
        /// <param name="message">A message that went over the wire, written whole under "msg".</param>
        public void Write(Timestamp at, string kind, string text, Message? message = null)
        {
            try
            {
                _entries.Add(new Entry(DateTime.Now, at, kind, text, message));
            }
            catch (InvalidOperationException)
            {
                // Completed: the daemon is past its last line.
            }
        }

        /// <summary>
        /// Writes one line now, on the caller's thread, past the queue: for the last
        /// words of a process that an unhandled exception is ending, which the
        /// writing thread would not live to write.
        /// </summary>
        public void WriteNow(Timestamp at, string kind, string text)
        {
            try
            {
                lock (_writeLock)
                {
                    if (_writer != null && _problem == null)
                        _writer.WriteLine(Line(new Entry(DateTime.Now, at, kind, text, null)));
                }
            }
            catch (Exception)
            {
                // The process is ending; stderr has it too.
            }
        }

        private void WriteOut()
        {
            foreach (var entry in _entries.GetConsumingEnumerable())
            {
                try
                {
                    WriteOne(entry);
                }
                catch (Exception failed)
                {
                    // Whatever it was, the file stops and the daemon is told; the
                    // queue is still emptied.
                    _problem ??= $"{failed.GetType().Name}: {failed.Message}";
                }
            }

            try
            {
                lock (_writeLock) _writer?.Dispose();
            }
            catch (Exception)
            {
            }
        }

        private void WriteOne(Entry entry)
        {
            if (_writer != null && _problem == null)
            {
                string line;

                try
                {
                    line = Line(entry);
                }
                catch (ArgumentException unwritable)
                {
                    // A message type with no JSON form: the line goes without it.
                    line = Line(new Entry(entry.Wall, entry.At, entry.Kind,
                        $"{entry.Text} [the message could not be written: {unwritable.Message}]", null));
                }

                try
                {
                    lock (_writeLock) _writer.WriteLine(line);
                }
                catch (Exception failed) when (failed is IOException || failed is UnauthorizedAccessException)
                {
                    _problem = $"{failed.GetType().Name}: {failed.Message}";
                }
            }

            if (_echo) Console.WriteLine($"{entry.Wall:HH:mm:ss.fff}  {entry.Text}");
        }

        private string Line(Entry entry)
        {
            var json = new JObject
            {
                ["wall"] = entry.Wall.ToString("yyyy-MM-ddTHH:mm:ss.fff"),
                ["tNs"] = entry.At.Nanoseconds,
                ["tS"] = Math.Round((entry.At.Nanoseconds - _originNanoseconds) / 1e9, 6),
                ["kind"] = entry.Kind,
                ["text"] = entry.Text
            };

            if (entry.Message != null) json["msg"] = MessageJson.ToJson(entry.Message);

            return json.ToString(Formatting.None);
        }

        public void Dispose()
        {
            _entries.CompleteAdding();
            _thread.Join(TimeSpan.FromSeconds(5));
        }

        private sealed class Entry
        {
            public Entry(DateTime wall, Timestamp at, string kind, string text, Message? message)
            {
                Wall = wall;
                At = at;
                Kind = kind;
                Text = text;
                Message = message;
            }

            public DateTime Wall { get; }
            public Timestamp At { get; }
            public string Kind { get; }
            public string Text { get; }
            public Message? Message { get; }
        }
    }
}
