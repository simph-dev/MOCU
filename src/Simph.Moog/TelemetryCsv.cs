using System;
using System.Globalization;
using System.IO;
using System.Linq;

using Simph.Moog.Protocol;

namespace Simph.Moog
{
    /// <summary>
    /// sent.csv, row by row: one packet that left the host per row. The probe
    /// writes it whole after a run, the daemon as it goes; one format, so the
    /// analysis tools read both. Times are seconds from <c>origin</c>.
    /// </summary>
    public sealed class SentCsv
    {
        public const string Header = "slot,sequence,duplicate,command,due_s,sent_s,late_us,gap_us,roll,pitch,yaw,surge,sway,heave";

        private readonly TextWriter _writer;
        private readonly long _origin;
        private long _previous = long.MinValue;

        public SentCsv(TextWriter writer, long originNanoseconds)
        {
            _writer = writer ?? throw new ArgumentNullException(nameof(writer));
            _origin = originNanoseconds;
            _writer.WriteLine(Header);
        }

        public void Write(in SentRecord r)
        {
            double due = Csv.Seconds(r.Due.Nanoseconds - _origin);
            double at = Csv.Seconds(r.Sent.Nanoseconds - _origin);
            double late = Csv.Micros(r.Sent.Nanoseconds - r.Due.Nanoseconds);
            double gap = _previous == long.MinValue ? 0 : Csv.Micros(r.Sent.Nanoseconds - _previous);
            _previous = r.Sent.Nanoseconds;

            _writer.WriteLine(string.Join(",",
                Csv.N(r.Slot), Csv.N(r.Sequence), r.IsDuplicate ? "1" : "0", r.Command.ToString(),
                Csv.F(due, 6), Csv.F(at, 6), Csv.F(late, 1), Csv.F(gap, 1),
                Csv.F(r.Pose.Roll, 7), Csv.F(r.Pose.Pitch, 7), Csv.F(r.Pose.Yaw, 7),
                Csv.F(r.Pose.Surge, 7), Csv.F(r.Pose.Sway, 7), Csv.F(r.Pose.Heave, 7)));
        }
    }


    /// <summary>received.csv, row by row: one status response per row.</summary>
    public sealed class ReceivedCsv
    {
        // Rotations come last, after the translations, so that every column of
        // the older logs, which have none, keeps its position and one reader
        // handles both. They are needed to check the tilt: a leg model fitted
        // without them takes the platform as level. Leg lengths and actuator
        // data follow for the same reason. Of the ten actuator floats only the
        // first three are written; the probe's summary says whether the other
        // seven were ever non-zero.
        public static readonly string Header =
            "mbc_count,mbc_step,received_s,gap_us,state,status_word,declared_echo,io,fault1,fault2,fault3,bytes,surge,sway,heave,roll,pitch,yaw," +
            "leg_a,leg_b,leg_c,leg_d,leg_e,leg_f," +
            string.Join(",", "abcdef".SelectMany(a => new[] { $"act_{a}0", $"act_{a}1", $"act_{a}2" }));

        private readonly TextWriter _writer;
        private readonly long _origin;
        private long _previous = long.MinValue;
        private uint _previousCount;

        public ReceivedCsv(TextWriter writer, long originNanoseconds)
        {
            _writer = writer ?? throw new ArgumentNullException(nameof(writer));
            _origin = originNanoseconds;
            _writer.WriteLine(Header);
        }

        public void Write(in ReceivedRecord r)
        {
            bool first = _previous == long.MinValue;
            double at = Csv.Seconds(r.Received.Nanoseconds - _origin);
            double gap = first ? 0 : Csv.Micros(r.Received.Nanoseconds - _previous);
            long step = first ? 0 : (long)r.Response.MbcPacketCount - _previousCount;
            _previous = r.Received.Nanoseconds;
            _previousCount = r.Response.MbcPacketCount;

            _writer.WriteLine(string.Join(",",
                Csv.N(r.Response.MbcPacketCount), Csv.N(step), Csv.F(at, 6), Csv.F(gap, 1),
                r.Response.State.ToString(),
                "0x" + r.Response.MachineStatusWord.ToString("X8"),
                Csv.N(r.Response.DeclaredRateEcho),
                r.Response.Io.ToString().Replace(", ", "+"),
                "0x" + r.Response.FaultWord1.ToString("X8"),
                "0x" + r.Response.FaultWord2.ToString("X8"),
                "0x" + r.Response.FaultWord3.ToString("X8"),
                Csv.N(r.Length),
                r.HasFeedback ? Csv.F(r.Feedback.Surge, 7) : "",
                r.HasFeedback ? Csv.F(r.Feedback.Sway, 7) : "",
                r.HasFeedback ? Csv.F(r.Feedback.Heave, 7) : "",
                r.HasFeedback ? Csv.F(r.Feedback.Roll, 8) : "",
                r.HasFeedback ? Csv.F(r.Feedback.Pitch, 8) : "",
                r.HasFeedback ? Csv.F(r.Feedback.Yaw, 8) : "",
                Floats(r.Bytes, FeedbackBlock.LegLengths, 6, i => i, 8),
                Floats(r.Bytes, FeedbackBlock.ActuatorData, 18, i => 10 * (i / 3) + i % 3, 6)));
        }

        /// <summary>
        /// Some values of one feedback block as CSV fields, or as many empty
        /// fields when the reply does not carry the block.
        /// </summary>
        private static string Floats(byte[] bytes, FeedbackBlock block, int count, Func<int, int> index, int digits)
        {
            if (!StatusResponse.TryReadBlock(bytes, block, out var values))
                return new string(',', count - 1);

            return string.Join(",", Enumerable.Range(0, count).Select(i => Csv.F(values[index(i)], digits)));
        }
    }


    internal static class Csv
    {
        public static double Seconds(long nanoseconds) => nanoseconds / 1e9;
        public static double Micros(long nanoseconds) => nanoseconds / 1e3;
        public static string N(long value) => value.ToString(CultureInfo.InvariantCulture);

        public static string F(double value, int decimals) =>
            value.ToString("F" + decimals, CultureInfo.InvariantCulture);
    }
}
