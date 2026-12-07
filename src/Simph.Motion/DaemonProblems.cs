using System;
using System.Collections.Generic;

using Simph.Core.Time;

using Simph.Moog;

namespace Simph.Motion
{
    /// <summary>
    /// What is wrong besides the state, for the status: the link to the MBC
    /// failing, telemetry or events.log not being written. Each new problem goes
    /// to events.log once (or, for events.log itself, to stderr). Touched by the
    /// loop thread only.
    /// </summary>
    public sealed class DaemonProblems
    {
        private static readonly TimeSpan LinkErrorsEvery = TimeSpan.FromSeconds(1);

        private readonly MachineLink _link;
        private readonly TelemetryRecorder _telemetry;
        private readonly EventLog _events;

        private Timestamp _linkErrorsCheckedAt;
        private int _sendFailuresBefore, _receiveFailuresBefore;
        private string _linkProblem = string.Empty;
        private string? _telemetryProblemNoted, _eventsProblemNoted;

        public DaemonProblems(MachineLink link, TelemetryRecorder telemetry, EventLog events)
        {
            _link = link ?? throw new ArgumentNullException(nameof(link));
            _telemetry = telemetry ?? throw new ArgumentNullException(nameof(telemetry));
            _events = events ?? throw new ArgumentNullException(nameof(events));
        }

        /// <summary>Once a second: socket errors on the MBC's link since the last look, for events.log and the status.</summary>
        public void NoteLinkErrors(Timestamp now)
        {
            if (now - _linkErrorsCheckedAt < LinkErrorsEvery) return;
            _linkErrorsCheckedAt = now;

            int send = _link.SendFailures, receive = _link.ReceiveFailures;
            int newSend = send - _sendFailuresBefore, newReceive = receive - _receiveFailuresBefore;
            _sendFailuresBefore = send;
            _receiveFailuresBefore = receive;

            if (newSend == 0 && newReceive == 0)
            {
                _linkProblem = string.Empty;
                return;
            }

            _linkProblem = $"the link to the MBC failed {newSend} sends and {newReceive} receives in the last second " +
                           $"(last: {_link.LastSocketError})";
            _events.Write(now, "mbc", _linkProblem);
        }

        /// <summary>Everything wrong besides the state, for the status; empty when nothing is.</summary>
        public string Describe(Timestamp now)
        {
            var telemetry = _telemetry.Problem;
            var events = _events.Problem;

            if (telemetry != null && telemetry != _telemetryProblemNoted)
            {
                _telemetryProblemNoted = telemetry;
                _events.Write(now, "problem", $"telemetry is not being written: {telemetry}");
            }

            if (events != null && events != _eventsProblemNoted)
            {
                _eventsProblemNoted = events;
                Console.Error.WriteLine($"events.log is not being written: {events}");
            }

            if (telemetry == null && events == null && _linkProblem.Length == 0) return string.Empty;

            var parts = new List<string>();
            if (telemetry != null) parts.Add($"telemetry is not being written: {telemetry}");
            if (events != null) parts.Add($"events.log is not being written: {events}");
            if (_linkProblem.Length > 0) parts.Add(_linkProblem);
            return string.Join("; ", parts);
        }
    }
}
