using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;

using Simph.Core.Geometry;
using Simph.Core.MotionProtocol;
using Simph.Core.Time;

using Simph.Moog;
using Simph.Moog.Protocol;
using Simph.Moog.Simulation;
using Simph.MotionLink;

namespace Simph.Motion
{
    /// <summary>
    /// A console client for driving the daemon by hand: engage, park, stop, and
    /// movements from wherever the platform holds. Every movement still goes
    /// through the daemon's checks.
    /// </summary>
    public static class ConsoleClient
    {
        public static int Run(int port, RigSetup setup)
        {
            using var client = new MotionClient(port, "console client");
            var clock = new SystemClock();
            int nextId = 1;
            var printer = new Thread(() => Print(client)) { IsBackground = true };
            printer.Start();
            new Thread(() => WatchConnection(client)) { IsBackground = true }.Start();

            Console.WriteLine("commands: engage | park | stop | status | wait seconds | move [headingDeg] [distanceM] [seconds] | back [seconds] | quit");

            while (true)
            {
                // A byte order mark arrives with the first line when the script is piped from PowerShell.
                var words = (Console.ReadLine() ?? "quit").TrimStart('﻿').Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (words.Length == 0) continue;

                double Arg(int i, double fallback) =>
                    words.Length > i ? double.Parse(words[i], CultureInfo.InvariantCulture) : fallback;

                var from = client.LastStatus?.Pose ?? setup.Neutral;

                switch (words[0])
                {
                    case "quit": return 0;
                    case "engage": client.Send(new EngageRequest()); break;
                    case "park": client.Send(new ParkRequest()); break;
                    case "stop": client.Send(new StopRequest()); break;
                    case "status": Console.WriteLine(Describe(client.LastStatus)); break;
                    case "wait": Thread.Sleep(TimeSpan.FromSeconds(Arg(1, 1.0))); break;

                    case "move":
                    {
                        double heading = Arg(1, 16.0) * Math.PI / 180.0;
                        double distance = Arg(2, 0.13);
                        var to = from + Pose6.Translation(distance * Math.Cos(heading), distance * Math.Sin(heading), 0);
                        Move(client, clock, nextId++, from, to, Arg(3, 1.0));
                        break;
                    }

                    case "back":
                        Move(client, clock, nextId++, from, setup.Neutral, Arg(1, 1.0));
                        break;

                    default:
                        Console.WriteLine("?");
                        break;
                }
            }
        }

        private static void Move(MotionClient client, IClock clock, int id, Pose6 from, Pose6 to, double seconds)
        {
            client.Send(new PrepareRequest(id, from, to, TimeSpan.FromSeconds(seconds), 3.0));

            // Prepared or refused; the printer shows either.
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
            while (DateTime.UtcNow < deadline)
            {
                var status = client.LastStatus;
                if (status != null && status.PreparedMovementId == id)
                {
                    client.Send(new StartRequest(id, clock.Now + TimeSpan.FromMilliseconds(100)));
                    return;
                }

                Thread.Sleep(5);
            }

            Console.WriteLine($"movement {id} was not prepared; not started");
        }

        /// <summary>Every reply as it comes, and the status whenever what it says changes.</summary>
        private static void Print(MotionClient client)
        {
            string lastStatus = string.Empty;

            while (true)
            {
                if (client.Received.TryTake(out var message, TimeSpan.FromMilliseconds(10)))
                    Console.WriteLine(Describe(message));

                var status = client.LastStatus;
                if (status == null) continue;

                string line = Describe(status);
                if (line == lastStatus) continue;

                Console.WriteLine(line);
                lastStatus = line;
            }
        }

        private static void WatchConnection(MotionClient client)
        {
            while (client.Connected) Thread.Sleep(100);
            Console.WriteLine($"disconnected: {client.DisconnectReason}");
        }

        private static string Describe(Message? message)
        {
            switch (message)
            {
                case null: return "no status yet";
                case HelloMessage m: return $"daemon {m.Program} {m.Build}, protocol {m.Protocol}, drives {m.Machine}";
                case StatusReport s: return $"[{s.State}] {s.Detail}{(s.Problem.Length > 0 ? $" (problem: {s.Problem})" : "")}";
                case PreparedReply m: return $"prepared {m.MovementId}{(m.Warnings.Length > 0 ? "; warnings: " + m.Warnings : "")}";
                case StartedReply m: return $"started {m.MovementId}";
                case RefusedReply m: return $"refused {m.Request} {m.MovementId}: {m.Reason}";
                case DroppedReply m: return $"dropped {m.MovementId}: {m.Reason}";
                case MovementDoneReport m:
                    return $"{(m.Stopped ? "stopped" : "done")} {m.MovementId} at {m.EndPose}: completed {m.Completed}; 10/50/90% at " +
                           $"{m.Platform10Milliseconds:F0}/{m.Platform50Milliseconds:F0}/{m.Platform90Milliseconds:F0} ms; " +
                           $"bend {m.BendMillimetres:F2} mm; end {m.EndErrorMillimetres:F2} mm; model rms {m.ModelRmsMillimetres:F2} mm";
                default: return message.Type.ToString();
            }
        }
    }
}
