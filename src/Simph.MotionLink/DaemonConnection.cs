using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Net.Sockets;
using System.Threading;

using Simph.Core.MotionProtocol;

namespace Simph.MotionLink
{
    /// <summary>How the connection to the daemon stands, for the control panel.</summary>
    public enum DaemonLinkState
    {
        /// <summary>Starting the daemon or waiting for it to listen.</summary>
        Connecting,

        Connected,

        /// <summary>No daemon runs and this connection will not start one; <see cref="DaemonConnection.Reason"/> says why.</summary>
        NoDaemon,

        /// <summary>
        /// The daemon that runs drives the other machine than the one asked for: the
        /// platform when the simulated MBC was, or the reverse. Left alone until
        /// <see cref="DaemonConnection.StartDaemon"/>; <see cref="DaemonConnection.Reason"/> says which.
        /// </summary>
        OtherMachine
    }


    /// <summary>
    /// Keeps the application connected to the motion daemon: starts the daemon if
    /// none runs, connects off the main thread, connects again when the connection
    /// drops, and hands the main thread what arrived. Unity's AppRoot owns one.
    ///
    /// Connecting is slow and is never done on the caller's thread: on this machine a
    /// connect to a port nobody listens on takes 2 s to fail (measured 2026-11-30), a
    /// frame's worth many times over. The daemon is started once per connection
    /// object, at the beginning: one that has gone since (stopped from the menu, or
    /// failed) is not started again behind the user's back; <see cref="StartDaemon"/>
    /// does that when asked.
    /// </summary>
    public sealed class DaemonConnection : IDisposable
    {
        private static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(1);

        private readonly DaemonStartInfo _start;
        private readonly int _port;
        private readonly string _program;
        private readonly string _lockName;
        private readonly Action<string> _log;
        private readonly bool? _simulated;
        private readonly Thread _worker;
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);

        private volatile MotionClient _client;
        private volatile StatusReport _status;
        private volatile DaemonLinkState _state = DaemonLinkState.Connecting;
        private volatile string _reason = "starting";
        private volatile bool _startAsked;
        private volatile bool _disposed;

        // A daemon of the other machine was found: not tried again until StartDaemon.
        private volatile bool _heldOff;

        /// <param name="start">How to start the daemon if none runs; null never starts one.</param>
        /// <param name="program">This side's name in the daemon's log.</param>
        /// <param name="log">Where to say what this connection does: Unity's console, a test's output.</param>
        /// <param name="simulated">
        /// Which machine the daemon must drive: true the simulated MBC, false the
        /// platform, null either. A daemon that drives the other one is refused before
        /// this side says Hello, so that a press meant for the simulator never moves
        /// the platform (Fable's S6, decision 7 of 2026-12-07).
        /// </param>
        public DaemonConnection(DaemonStartInfo start, int port = MotionClient.DefaultPort, string program = "Unity",
            Action<string> log = null, string lockName = DaemonInstance.LockName, bool? simulated = null)
        {
            _start = start;
            _port = port;
            _program = program;
            _lockName = lockName;
            _log = log ?? (_ => { });
            _simulated = simulated;
            _startAsked = start != null;

            _worker = new Thread(Work) { IsBackground = true, Name = "simph-daemon-connection" };
            _worker.Start();
        }

        public DaemonLinkState State => _state;

        /// <summary>Why the connection is not up, in words; empty while it is.</summary>
        public string Reason => _state == DaemonLinkState.Connected ? string.Empty : _reason;

        /// <summary>
        /// The daemon's latest status as of the last <see cref="Poll"/>, or null before
        /// the first; kept after the connection drops.
        /// </summary>
        public StatusReport Status => _status;

        /// <summary>The daemon's Hello while connected: its protocol, its build, what it drives.</summary>
        public HelloMessage Daemon => _client?.Daemon;

        /// <summary>The daemon's platform while connected: its neutral, limits, model and calibrations, and the daemon's run.</summary>
        public RigReport Rig => _client?.Rig;

        /// <summary>
        /// Once per frame on the main thread: moves the replies and reports the daemon
        /// sent since the last call into <paramref name="into"/>, in order, and takes
        /// the latest status into <see cref="Status"/>. Statuses are not among the
        /// messages: the latest is all a frame needs.
        /// </summary>
        public void Poll(List<Message> into)
        {
            var client = _client;
            if (client == null) return;

            var status = client.LastStatus;
            if (status != null) _status = status;

            while (client.Received.TryTake(out var message)) into.Add(message);
        }

        /// <summary>
        /// Queues a request and returns at once: the main thread never waits on the
        /// daemon. False when not connected, and nothing is sent.
        /// </summary>
        public bool Send(Message request)
        {
            var client = _client;
            return client != null && client.Send(request);
        }

        /// <summary>
        /// Starts the daemon now if none runs, as at the beginning, and tries again a
        /// daemon of the other machine that was left alone.
        /// </summary>
        public void StartDaemon()
        {
            if (_disposed) return;

            _heldOff = false;
            if (_start != null) _startAsked = true;
            _wake.Set();
        }

        private void Work()
        {
            while (!_disposed)
            {
                try
                {
                    LookAfterTheConnection();
                }
                catch (Exception failed)
                {
                    // Anything at all: this thread is the application's only way to
                    // the daemon, and an exception that ended it would leave the panel
                    // "Connecting" for good, or end a process other than Unity's.
                    _reason = $"the connection's worker failed, trying again: {failed.GetType().Name}: {failed.Message}";
                    _state = DaemonLinkState.Connecting;
                    SafeLog(_reason);
                }

                try
                {
                    _wake.WaitOne(RetryEvery);
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
            }
        }

        private void LookAfterTheConnection()
        {
            var client = _client;

            if (client != null && !client.Connected)
            {
                string reason = client.DisconnectReason ?? "the connection dropped";

                // Once, not every second: a daemon taken by another client turns
                // this one away on every try.
                if (reason != _reason) SafeLog($"Motion daemon: connection ended: {reason}");

                _reason = reason;
                _state = DaemonLinkState.Connecting;
                _client = null;
                client.Dispose();
                client = null;
            }

            if (client == null && !_heldOff) TryConnect();
        }

        /// <summary>The log is the caller's (Unity's console); a failure in it is not this thread's to die of.</summary>
        private void SafeLog(string text)
        {
            try
            {
                _log(text);
            }
            catch (Exception)
            {
            }
        }

        private void TryConnect()
        {
            if (!DaemonInstance.IsRunning(_lockName))
            {
                if (!_startAsked)
                {
                    _state = DaemonLinkState.NoDaemon;
                    _reason = "no motion daemon runs";
                    return;
                }

                _startAsked = false;
                if (!Launch()) return;
            }

            _state = DaemonLinkState.Connecting;

            MotionClient connected;
            try
            {
                connected = new MotionClient(_port, _program, _simulated);
            }
            catch (SocketException)
            {
                // Started but not listening yet: its lock comes before its port.
                _reason = "waiting for the daemon to listen";
                return;
            }

            if (connected.DrivesOtherMachine)
            {
                // Not tried again by itself: the right daemon can start only once this
                // one is stopped, and a try every second would fill the logs.
                _heldOff = true;
                _reason = $"{connected.DisconnectReason}. Stop that daemon, then connect again";
                _state = DaemonLinkState.OtherMachine;
                SafeLog($"Motion daemon: {_reason}");
                connected.Dispose();
                return;
            }

            // Turned away before this side's Hello (another client holds the daemon, or
            // it speaks another protocol): said once, as a dropped connection is.
            if (!connected.Connected)
            {
                string reason = connected.DisconnectReason ?? "the daemon closed the connection";
                if (reason != _reason) SafeLog($"Motion daemon: {reason}");
                _reason = reason;
                connected.Dispose();
                return;
            }

            _client = connected;
            _state = DaemonLinkState.Connected;
            SafeLog($"Motion daemon: connected on port {_port}");
        }

        private bool Launch()
        {
            try
            {
                var started = DaemonLauncher.Start(_start.ExePath, _start.Arguments);
                SafeLog(started.LeftStartersJob
                    ? $"Motion daemon started without a window: pid {started.ProcessId}, outside this process's job."
                    : $"Motion daemon started (pid {started.ProcessId}) inside this process's job: Windows did not let it leave.");
                _reason = "waiting for the daemon to listen";
                return true;
            }
            catch (Exception failed) when (failed is FileNotFoundException || failed is Win32Exception)
            {
                _state = DaemonLinkState.NoDaemon;
                _reason = $"could not start the daemon: {failed.Message}";
                SafeLog($"Motion daemon: {_reason}");
                return false;
            }
        }

        /// <summary>Closes the connection; the daemon stays (it holds the platform 10 s, then parks).</summary>
        public void Dispose()
        {
            if (_disposed) return;

            _disposed = true;
            _wake.Set();
            _worker.Join(TimeSpan.FromSeconds(3));
            _client?.Dispose();
            _client = null;
            _wake.Dispose();
        }
    }


    /// <summary>The daemon's executable and its command line, for <see cref="DaemonConnection"/> to start it with.</summary>
    public sealed class DaemonStartInfo
    {
        public DaemonStartInfo(string exePath, string arguments)
        {
            ExePath = exePath ?? throw new ArgumentNullException(nameof(exePath));
            Arguments = arguments ?? string.Empty;
        }

        public string ExePath { get; }
        public string Arguments { get; }
    }
}
