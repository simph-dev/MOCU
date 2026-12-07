using System;
using System.IO;
using System.Linq;

using Newtonsoft.Json.Linq;

using Simph.Core.MotionProtocol;
using Simph.Core.Time;
using Simph.Motion;

namespace Simph.Core.Tests;

/// <summary>events.log: its thread must outlive anything one entry can throw.</summary>
public class EventLogTests
{
    /// <summary>A message the JSON code has never heard of, as a new one added in a hurry would be.</summary>
    private sealed class Unheard : Message
    {
        public override MessageType Type => MessageType.Heartbeat;
    }

    private static string[] LinesOf(string folder) => File.ReadAllLines(Path.Combine(folder, "events.log"));

    /// <summary>
    /// Fable's M3 (2026-12-07): a message without a JSON form threw on this thread,
    /// and the exception ended the daemon with the platform up. Now the line goes
    /// without the message, saying so, and the log goes on.
    /// </summary>
    [Fact]
    public void A_message_that_cannot_be_written_leaves_a_line_saying_so_and_the_log_goes_on()
    {
        string folder = Path.Combine(Path.GetTempPath(), "simph-events-" + Guid.NewGuid().ToString("N"));

        try
        {
            var log = new EventLog(folder, echoToConsole: false, Timestamp.Zero);
            log.Write(new Timestamp(1_000), "reply", "-> something new", new Unheard());
            log.Write(new Timestamp(2_000), "daemon", "still here");
            log.Dispose();

            var lines = LinesOf(folder).Select(JObject.Parse).ToList();
            Assert.Equal(2, lines.Count);
            Assert.Contains("the message could not be written", lines[0].Value<string>("text"));
            Assert.Null(lines[0]["msg"]);
            Assert.Equal("still here", lines[1].Value<string>("text"));
            Assert.Null(log.Problem);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>What the daemon's handler of unhandled exceptions writes: at once, past the queue.</summary>
    [Fact]
    public void A_line_written_now_is_in_the_file_before_the_queue_is_emptied()
    {
        string folder = Path.Combine(Path.GetTempPath(), "simph-events-" + Guid.NewGuid().ToString("N"));

        try
        {
            var log = new EventLog(folder, echoToConsole: false, Timestamp.Zero);
            log.WriteNow(new Timestamp(3_000), "failure", "unhandled exception on thread test");
            log.Dispose();

            var line = JObject.Parse(Assert.Single(LinesOf(folder)));
            Assert.Equal("failure", line.Value<string>("kind"));
            Assert.Equal(3_000, line.Value<long>("tNs"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
