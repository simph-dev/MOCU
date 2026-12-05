using System;
using System.Collections.Generic;

using Simph.Core.Geometry;
using Simph.Core.MotionProtocol;
using Simph.Core.Time;
using Simph.MotionLink;

using UnityEngine;

namespace Simph.Unity
{
    /// <summary>
    /// A bench for the motion daemon until the UI framework (architecture D17) is
    /// written: the link, what the daemon drives, its state, the poses, the loop's
    /// rate, and buttons for Engage, a movement there and back, Stop and Park, each
    /// greyed out by <see cref="RequestRules"/>. A tool for the developer, not the
    /// researchers' panel; IMGUI because it needs no assets and goes with one file.
    /// </summary>
    public sealed class MotionBenchPanel : MonoBehaviour
    {
        [SerializeField] private float distanceMetres = 0.13f;
        [SerializeField] private float headingDegrees = 16f;
        [SerializeField] private float durationSeconds = 1f;

        private const int LinesKept = 10;

        private readonly SystemClock _clock = new SystemClock();
        private readonly List<string> _lines = new List<string>();
        private int _nextMovementId = 1;
        private int _startWhenPrepared;

        // Where the platform rose to: Back returns there.
        private Pose6? _home;
        private ServiceState? _lastState;

        // The loop over about a second, summed from the statuses' counts.
        private long _windowStartNanoseconds;
        private int _sent, _dropped, _replies;
        private double _lateMaxMicroseconds;
        private string _loopLine = "loop: no status yet";

        private void Update()
        {
            var root = AppRoot.Instance;
            if (root == null || root.Motion == null) return;

            foreach (var message in root.MotionMessages)
            {
                switch (message)
                {
                    case StatusReport status:
                        CountLoop(status);
                        NoteHome(status);
                        break;

                    case PreparedReply prepared when prepared.MovementId == _startWhenPrepared:
                        _startWhenPrepared = 0;
                        root.Motion.Send(new StartRequest(prepared.MovementId, _clock.Now + TimeSpan.FromMilliseconds(100)));
                        Note($"prepared {prepared.MovementId}; starts in 100 ms");
                        break;

                    case StartedReply started:
                        Note($"started {started.MovementId}");
                        break;

                    case RefusedReply refused:
                        if (refused.MovementId == _startWhenPrepared) _startWhenPrepared = 0;
                        Note($"refused {refused.Request} {refused.MovementId}: {refused.Reason}");
                        break;

                    case MovementDoneReport done:
                        Note($"done {done.MovementId}: 10/50/90% at {done.Platform10Milliseconds:F0}/{done.Platform50Milliseconds:F0}/" +
                             $"{done.Platform90Milliseconds:F0} ms, bend {done.BendMillimetres:F2} mm, end {done.EndErrorMillimetres:F2} mm");
                        break;
                }
            }
        }

        private void OnGUI()
        {
            GUILayout.BeginArea(new Rect(12, 12, 560, Screen.height - 24), GUI.skin.box);
            GUILayout.Label("Motion bench: the daemon from Unity (a developer's tool)");

            var root = AppRoot.Instance;
            if (root == null || root.Motion == null)
            {
                GUILayout.Label("No AppRoot in the scene.");
                GUILayout.EndArea();
                return;
            }

            var link = root.Motion;
            var status = link.Status;
            var daemon = link.Daemon;

            GUILayout.Label($"Link: {link.State}{(link.Reason.Length > 0 ? ": " + link.Reason : string.Empty)}");
            if (daemon != null) MachineLine(daemon);

            if (status != null)
            {
                string age = double.IsInfinity(status.ReplyAgeMilliseconds) ? "never" : $"{status.ReplyAgeMilliseconds:F0} ms ago";
                GUILayout.Label($"State: {status.State}    MBC state: {MachineState(status.MachineStateCode)}, last reply {age}");
                GUILayout.Label($"Detail: {status.Detail}");
                GUILayout.Label($"Commanded: {Describe(status.Pose)}");
                GUILayout.Label($"Reported:  {(status.ReportedPose.HasValue ? Describe(status.ReportedPose.Value) : "none yet")}");
                GUILayout.Label(_loopLine);
                if (status.Problem.Length > 0) GUILayout.Label($"Problem: {status.Problem}");
            }

            bool up = link.State == DaemonLinkState.Connected && status != null;
            var state = status?.State ?? ServiceState.NoMachine;
            bool canMove = up && _startWhenPrepared == 0 && RequestRules.Accepts(state, MessageType.Start);

            GUILayout.BeginHorizontal();
            if (Button("Engage", up && RequestRules.Accepts(state, MessageType.Engage))) link.Send(new EngageRequest());
            if (Button("Move", canMove)) MoveTo(status.Pose + Away());
            if (Button("Back", canMove && _home.HasValue)) MoveTo(_home.Value);
            if (Button("Stop", up && RequestRules.Accepts(state, MessageType.Stop))) link.Send(new StopRequest());
            if (Button("Park", up && RequestRules.Accepts(state, MessageType.Park))) link.Send(new ParkRequest());
            GUILayout.EndHorizontal();

            if (link.State == DaemonLinkState.NoDaemon && GUILayout.Button("Start the daemon")) link.StartDaemon();

            GUILayout.Label($"Move: {distanceMetres * 100:F0} cm at {headingDegrees:F0}° over {durationSeconds:F1} s " +
                            "(set on this component); Back: to where the platform rose to.");

            foreach (var line in _lines) GUILayout.Label(line);
            GUILayout.EndArea();
        }

        /// <summary>Says in red when a press moves the real platform.</summary>
        private static void MachineLine(HelloMessage daemon)
        {
            bool simulated = daemon.Machine == "simulated MBC";
            var before = GUI.color;
            if (!simulated) GUI.color = new Color(1f, 0.35f, 0.35f);

            GUILayout.Label(simulated
                ? "Drives: the simulated MBC"
                : $"DRIVES THE PLATFORM: {(daemon.Machine.Length > 0 ? daemon.Machine : "a daemon that does not say what it drives")}");

            GUI.color = before;
        }

        private static bool Button(string text, bool enabled)
        {
            bool before = GUI.enabled;
            GUI.enabled = enabled;
            bool pressed = GUILayout.Button(text, GUILayout.Width(100));
            GUI.enabled = before;
            return pressed;
        }

        private Pose6 Away()
        {
            double heading = headingDegrees * Math.PI / 180.0;
            return Pose6.Translation(distanceMetres * Math.Cos(heading), distanceMetres * Math.Sin(heading), 0);
        }

        private void MoveTo(Pose6 to)
        {
            var root = AppRoot.Instance;
            var from = root.Motion.Status.Pose;
            int id = _nextMovementId++;

            _startWhenPrepared = id;
            root.Motion.Send(new PrepareRequest(id, from, to, TimeSpan.FromSeconds(durationSeconds), 3.0));
            Note($"prepare {id}");
        }

        private void NoteHome(StatusReport status)
        {
            if (_lastState == ServiceState.Engaging && status.State == ServiceState.Holding) _home = status.Pose;
            if (status.State == ServiceState.Ready) _home = null;
            _lastState = status.State;
        }

        private void CountLoop(StatusReport status)
        {
            if (_windowStartNanoseconds == 0) _windowStartNanoseconds = status.At.Nanoseconds;

            _sent += status.Loop.SlotsSent;
            _dropped += status.Loop.SlotsDropped;
            _replies += status.Loop.RepliesReceived;
            if (status.Loop.LateMaxMicroseconds > _lateMaxMicroseconds) _lateMaxMicroseconds = status.Loop.LateMaxMicroseconds;

            double seconds = (status.At.Nanoseconds - _windowStartNanoseconds) / 1e9;
            if (seconds < 1) return;

            _loopLine = $"loop: {_sent / seconds:F0} sent/s, {_replies / seconds:F0} replies/s, {_dropped} slots dropped, " +
                        $"latest send {_lateMaxMicroseconds:F0} us after its slot";
            _windowStartNanoseconds = status.At.Nanoseconds;
            _sent = _dropped = _replies = 0;
            _lateMaxMicroseconds = 0;
        }

        private void Note(string line)
        {
            _lines.Insert(0, $"{DateTime.Now:HH:mm:ss}  {line}");
            if (_lines.Count > LinesKept) _lines.RemoveAt(_lines.Count - 1);
        }

        private static string MachineState(byte code) =>
            code == StatusReport.NoMachineState ? "no reply" : $"0x{code:X}";

        private static string Describe(Pose6 pose) =>
            $"surge {pose.Surge * 1000:F1} sway {pose.Sway * 1000:F1} heave {pose.Heave * 1000:F1} mm, " +
            $"roll {pose.Roll * 180 / Math.PI:F2} pitch {pose.Pitch * 180 / Math.PI:F2} yaw {pose.Yaw * 180 / Math.PI:F2}°";
    }
}
