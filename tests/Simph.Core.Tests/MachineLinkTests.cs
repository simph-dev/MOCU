using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;

using Simph.Core.Geometry;
using Simph.Core.Time;
using Simph.Moog;
using Simph.Moog.Protocol;
using Simph.Moog.Simulation;

namespace Simph.Core.Tests;

/// <summary>The UDP link to the MBC on loopback, against the simulated MBC.</summary>
[Collection(RealTimeTests.Name)]
public class MachineLinkTests
{
    private static int FreeUdpPort()
    {
        using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        probe.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.LocalEndPoint!).Port;
    }

    /// <summary>
    /// The daemon may start before the MBC's program listens. Windows answers a
    /// datagram to a closed port with ICMP "port unreachable", and the socket then
    /// reports it on the next receive; the link must keep listening through that.
    /// </summary>
    [Fact]
    public void Replies_are_heard_when_the_MBC_starts_listening_after_the_link()
    {
        var clock = new SystemClock();
        var mbcAt = new IPEndPoint(IPAddress.Loopback, FreeUdpPort());
        uint word = StatusResponseWord.Build(1000);

        using var link = new MachineLink(new IPEndPoint(IPAddress.Loopback, 0), mbcAt, clock);

        for (int slot = 0; slot < 50; slot++)
        {
            link.Send(slot, clock.Now, MotionCommand.Null, word, Pose6.Zero);
            Thread.Sleep(1);
        }

        using var mbc = new FakeMbcServer(mbcAt, clock);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        for (int slot = 50; link.ResponseCount == 0; slot++)
        {
            Assert.True(DateTime.UtcNow < deadline, "no reply from the MBC that started listening late");
            link.Send(slot, clock.Now, MotionCommand.Null, word, Pose6.Zero);
            Thread.Sleep(1);
        }
    }
}
