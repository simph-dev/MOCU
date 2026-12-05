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
        NoDaemon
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
        private readonly Thread _worker;
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);

        private volatile MotionClient _client;
        private volatile StatusReport _status;
        private volatile DaemonLinkState _state = DaemonLinkState.Connecting;
        private volatile string _reason = "starting";
        private volatile bool _startAsked;
        private volatile bool _disposed;

        /// <param name="start">How to start the daemon if none runs; null never starts one.</param>
        /// <param name="program">This side's name in the daemon's log.</param>
        /// <param name="log">Where to say what this connection does: Unity's console, a test's output.</param>
        public DaemonConnection(DaemonStartInfo start, int port = MotionClient.DefaultPort, string program = "Unity",
            Action<string> log = null, string lockName = DaemonInstance.LockName)
        {
            _start = start;
            _port = port;
            _program = program;
            _lockName = lockName;
            _log = log ?? (_ => { });
            _startAsked = start != null;

            _worker = new Thread(Work) { IsBackground = true, Name = "simph-daemon-connection" };
            _worker.Start();
        }

        public DaemonLinkState State => _state;

        /// <summary>Why the connection is not up, in words; empty while it is.</summary>
        public string Reason => _state == DaemonLinkState.Connected ? string.Empty : _reason;

        /// <summary>The daemon's latest status, or null before the first; kept after the connection drops.</summary>
        public StatusReport Status => _status;

        /// <summary>The daemon's Hello while connected: its protocol and build.</summary>
        public HelloMessage Daemon => _client?.Daemon;

        /// <summary>
        /// Once per frame on the main thread: moves what the daemon said since the last
        /// call into <paramref name="into"/>, in order, and keeps <see cref="Status"/>.
        /// </summary>
        public void Poll(List<Message> into)
        {
            var client = _client;
            if (client == null) return;

            while (client.Received.TryTake(out var message))
            {
                if (message is StatusReport status) _status = status;
                into.Add(message);
            }
        }

        /// <summary>Sends a request; false when not connected, and nothing is sent.</summary>
        public bool Send(Message request)
        {
            var client = _client;
            if (client == null || !client.Connected) return false;

            try
            {
                client.Send(request);
                return true;
            }
            catch (IOException)
            {
                return false;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }

        /// <summary>Starts the daemon now if none runs, as at the beginning.</summary>
        public void StartDaemon()
        {
            if (_start == null) return;

            _startAsked = true;
            _wake.Set();
        }

        private void Work()
        {
            while (!_disposed)
            {
                var client = _client;

                if (client != null && !client.Connected)
                {
                    string reason = client.DisconnectReason ?? "the connection dropped";

                    // Once, not every second: a daemon taken by another client turns
                    // this one away on every try.
                    if (reason != _reason) _log($"Motion daemon: connection ended: {reason}");

                    _reason = reason;
                    _state = DaemonLinkState.Connecting;
                    _client = null;
                    client.Dispose();
                    client = null;
                }

                if (client == null) TryConnect();

                _wake.WaitOne(RetryEvery);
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
                connected = new MotionClient(_port, _program);
            }
            catch (SocketException)
            {
                // Started but not listening yet: its lock comes before its port.
                _reason = "waiting for the daemon to listen";
                return;
            }

            _client = connected;
            _state = DaemonLinkState.Connected;
            _log($"Motion daemon: connected on port {_port}");
        }

        private bool Launch()
        {
            try
            {
                var started = DaemonLauncher.Start(_start.ExePath, _start.Arguments);
                _log(started.LeftStartersJob
                    ? $"Motion daemon started without a window: pid {started.ProcessId}, outside this process's job."
                    : $"Motion daemon started (pid {started.ProcessId}) inside this process's job: Windows did not let it leave.");
                _reason = "waiting for the daemon to listen";
                return true;
            }
            catch (Exception failed) when (failed is FileNotFoundException || failed is Win32Exception)
            {
                _state = DaemonLinkState.NoDaemon;
                _reason = $"could not start the daemon: {failed.Message}";
                _log($"Motion daemon: {_reason}");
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
