using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;

using Simph.Core.MotionProtocol;
using Simph.Core.Time;
using Simph.Moog;
using Simph.Moog.Protocol;
using Simph.Moog.Simulation;
using Simph.Motion;
using Simph.MotionLink;

namespace Simph.Core.Tests;

/// <summary>
/// What Unity's AppRoot keeps: the connection to the daemon, against the whole daemon
/// and the simulated MBC in this process. The daemon here takes no machine-wide lock,
/// so each test holds a lock of its own name to stand for "a daemon runs".
/// </summary>
public class DaemonConnectionTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(8);

    private static readonly Random Ports = new Random();

    /// <summary>
    /// A free port below Windows' ephemeral range (49152 up), which the other tests'
    /// daemons get theirs from: a connection here retries its port while its daemon
    /// is away, and must not find another test's daemon there.
    /// </summary>
    private static int FreeTcpPort()
    {
        while (true)
        {
            int port;
            lock (Ports) port = Ports.Next(40000, 49000);

            var probe = new TcpListener(IPAddress.Loopback, port);
            try
            {
                probe.Start();
                return port;
            }
            catch (SocketException)
            {
            }
            finally
            {
                probe.Stop();
            }
        }
    }

    private static string NewLockName() => @"Local\Simph.Motion.test-" + Guid.NewGuid().ToString("N");

    private sealed class Daemon : IDisposable
    {
        public readonly FakeMbcServer Mbc;
        public readonly MotionDaemon Running;
        private readonly string _folder = Path.Combine(Path.GetTempPath(), "simph-connection-" + Guid.NewGuid().ToString("N"));

        public Daemon(int port)
        {
            var clock = new SystemClock();
            Mbc = new FakeMbcServer(new IPEndPoint(IPAddress.Loopback, 0), clock, new MbcTimings(
                powerUp: TimeSpan.FromMilliseconds(200), rise: TimeSpan.FromMilliseconds(300),
                park: TimeSpan.FromMilliseconds(300), parkTail: TimeSpan.FromMilliseconds(100)));
            Running = new MotionDaemon(new DaemonOptions(RigSetup.Load(RigSetup.DefaultPath),
                new IPEndPoint(IPAddress.Loopback, 0), Mbc.EndPoint, port, _folder, StatusResponseWord.Build(1000),
                echoEvents: false, simulatedMbc: true));
        }

        public void Dispose()
        {
            Running.Dispose();
            Mbc.Dispose();
            try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>Polls as Unity's frame does, until <paramref name="done"/> or the time is up.</summary>
    private static List<Message> PollUntil(DaemonConnection connection, Func<List<Message>, bool> done)
    {
        var all = new List<Message>();
        var deadline = DateTime.UtcNow + Wait;

        while (!done(all))
        {
            Assert.True(DateTime.UtcNow < deadline, $"still {connection.State}: {connection.Reason}");
            connection.Poll(all);
            Thread.Sleep(11);
        }

        return all;
    }

    [Fact]
    public void It_connects_to_a_running_daemon_and_drives_it_from_polls()
    {
        int port = FreeTcpPort();
        string lockName = NewLockName();
        using var held = DaemonInstance.TryAcquire(lockName);
        using var daemon = new Daemon(port);
        using var connection = new DaemonConnection(null, port, "test", lockName: lockName);

        PollUntil(connection, _ => connection.State == DaemonLinkState.Connected && connection.Status != null);
        Assert.Equal(ServiceState.Ready, connection.Status!.State);
        Assert.Equal("Simph.Motion", connection.Daemon!.Program);
        Assert.Equal("simulated MBC", connection.Daemon.Machine);

        Assert.True(connection.Send(new EngageRequest()));
        PollUntil(connection, _ => connection.Status!.State == ServiceState.Holding);
    }

    [Fact]
    public void With_no_daemon_and_none_to_start_it_says_so()
    {
        using var connection = new DaemonConnection(null, FreeTcpPort(), "test", lockName: NewLockName());

        PollUntil(connection, _ => connection.State == DaemonLinkState.NoDaemon);
        Assert.Contains("no motion daemon runs", connection.Reason);
        Assert.False(connection.Send(new EngageRequest()));
    }

    /// <summary>A daemon restarted on the same port is found again without the caller doing anything.</summary>
    [Fact]
    public void It_connects_again_to_a_daemon_that_came_back()
    {
        int port = FreeTcpPort();
        string lockName = NewLockName();
        using var held = DaemonInstance.TryAcquire(lockName);
        using var connection = new DaemonConnection(null, port, "test", lockName: lockName);

        using (var first = new Daemon(port))
        {
            PollUntil(connection, _ => connection.State == DaemonLinkState.Connected);
        }

        PollUntil(connection, _ => connection.State != DaemonLinkState.Connected);
        Assert.NotEqual(string.Empty, connection.Reason);

        using var second = new Daemon(port);
        var messages = PollUntil(connection, seen => connection.State == DaemonLinkState.Connected && seen.OfType<StatusReport>().Any());
        Assert.Equal(ServiceState.Ready, messages.OfType<StatusReport>().Last().State);
    }
}
