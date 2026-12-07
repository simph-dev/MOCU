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
    public static class Program
    {
        /// <summary>The loopback port clients connect to unless told otherwise.</summary>
        public const int DefaultPort = MotionClient.DefaultPort;

        /// <summary>Exit code of a daemon that found another one running and left everything alone.</summary>
        public const int ExitAnotherDaemonRuns = 3;

        /// <summary>Exit code of a daemon that ended on a fault of its own; events.log says which.</summary>
        public const int ExitFailed = 4;

        /// <summary>Exit code of a daemon that found its MBC or client port taken, by v1's MoogControl for one.</summary>
        public const int ExitPortTaken = 5;

        /// <summary>
        /// How long the platform may be down with no client before the daemon leaves:
        /// Unity stops it when it quits, and this ends it when Unity is gone without
        /// saying so. A minute, so that restarting Unity does not restart the daemon.
        /// </summary>
        public static readonly TimeSpan DefaultIdleExit = TimeSpan.FromSeconds(60);

        private const string Usage =
@"Simph.Motion - the motion daemon: streams to the MBC at 1 kHz and takes movements
from one client (Unity, or the console client below) over loopback TCP, one JSON
object per line.

  Simph.Motion [options]           run the daemon
  Simph.Motion client [--port N]   console client: engage, park, stop, move, back, status, quit

Options:
  --setup FILE      rig setup (default rig-setup.json next to the exe)
  --port N          client port on 127.0.0.1 (default 47210)
  --logs DIR        where each run's folder goes (default motion-logs)
  --fake-mbc        talk to a simulated MBC on loopback instead of the platform
  --quiet           do not echo events.log to the console
  --idle-exit S     leave once the platform has been down with no client for S
                    seconds (default 60; 0 never)
  --run-seconds S   park if up and exit after S seconds, for unattended checks

Each run's folder holds run.json, events.log (JSON lines) and the whole stream in
sent.csv.gz and received.csv.gz. Ctrl+C parks the platform if it is up (back to
neutral first) and exits once it is down; a second Ctrl+C drops the stream, and
the MBC parks by itself after its timeout. Unity starts the daemon without a
window and stops it the same way as the first Ctrl+C, from its menu and when it
quits. Closing the window, logging off or shutting Windows down asks for the same
park, for up to 4 of the 5 s Windows allows; then the stream drops, as after a
second Ctrl+C.

One daemon runs per machine: a second one exits at once with code 3 and touches
nothing. Exit codes: 0 done, 2 bad arguments or rig setup, 3 another daemon runs,
4 the daemon failed (events.log says where), 5 a port it needs is taken (v1's
MoogControl.exe uses the same MBC port).";

        public static int Main(string[] args)
        {
            if (args.Contains("--help") || args.Contains("-h"))
            {
                Console.WriteLine(Usage);
                return 0;
            }

            int port = DefaultPort;
            string setupPath = RigSetup.DefaultPath;
            string logs = "motion-logs";
            bool fake = false, quiet = false, client = false;
            double? runSeconds = null;
            TimeSpan? idleExit = DefaultIdleExit;

            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "client": client = true; break;
                    case "--fake-mbc": fake = true; break;
                    case "--quiet": quiet = true; break;
                    case "--port": port = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                    case "--setup": setupPath = args[++i]; break;
                    case "--logs": logs = args[++i]; break;
                    case "--run-seconds": runSeconds = double.Parse(args[++i], CultureInfo.InvariantCulture); break;

                    case "--idle-exit":
                        double idleSeconds = double.Parse(args[++i], CultureInfo.InvariantCulture);
                        idleExit = idleSeconds > 0 ? TimeSpan.FromSeconds(idleSeconds) : (TimeSpan?)null;
                        break;
                    default:
                        Console.Error.WriteLine($"Unknown argument {args[i]}.");
                        Console.Error.WriteLine(Usage);
                        return 2;
                }
            }

            RigSetup setup;
            try
            {
                setup = RigSetup.Load(setupPath);
            }
            catch (Exception unreadable) when (unreadable is IOException || unreadable is FormatException ||
                                               unreadable is System.Text.Json.JsonException || unreadable is ArgumentException)
            {
                Console.Error.WriteLine($"Cannot read the rig setup {setupPath}: {unreadable.Message}");
                return 2;
            }

            return client ? ConsoleClient.Run(port, setup) : RunDaemon(setup, port, logs, fake, quiet, runSeconds, idleExit);
        }

        private static int RunDaemon(RigSetup setup, int port, string logs, bool fake, bool quiet, double? runSeconds,
            TimeSpan? idleExit)
        {
            // Before anything else, with the simulated MBC too: the MBC, its UDP port and
            // the client port are the machine's, and a second daemon used to get in the
            // first one's way before failing on the port. Released last, after the daemon
            // below has stopped and closed its ports.
            using var instance = DaemonInstance.TryAcquire();
            if (instance == null)
            {
                Console.Error.WriteLine($"Another motion daemon is running ({DescribeOtherDaemons()}); this one exits and touches nothing.");
                return ExitAnotherDaemonRuns;
            }

            // High for this process only (architecture D5): other processes keep
            // their priorities, unlike MOCU-MoogControl's SystemOptimizer, which
            // lowered theirs.
            try
            {
                System.Diagnostics.Process.GetCurrentProcess().PriorityClass = System.Diagnostics.ProcessPriorityClass.High;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                Console.WriteLine("could not raise the process priority; running at normal priority");
            }

            var clock = new SystemClock();
            FakeMbcServer? fakeMbc = null;

            var host = setup.Host;
            var mbc = setup.Mbc;

            if (fake)
            {
                fakeMbc = new FakeMbcServer(new IPEndPoint(IPAddress.Loopback, 0), clock);
                host = new IPEndPoint(IPAddress.Loopback, 0);
                mbc = fakeMbc.EndPoint;
            }

            string folder = Path.Combine(logs, $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss}{(fake ? "_fake-mbc" : "")}");

            // Leg lengths, DOF and actuator data in every reply, as in the calibration runs.
            uint statusWord = StatusResponseWord.Build(1000,
                StatusResponseWord.FeedbackLength | StatusResponseWord.FeedbackDof | StatusResponseWord.FeedbackActuator);

            MotionDaemon started;
            try
            {
                started = new MotionDaemon(new DaemonOptions(setup, host, mbc, port, folder, statusWord,
                    echoEvents: !quiet, idleExit: idleExit, simulatedMbc: fake));
            }
            catch (System.Net.Sockets.SocketException taken) when (taken.SocketErrorCode == System.Net.Sockets.SocketError.AddressAlreadyInUse)
            {
                // v1's MoogControl.exe binds the same host port for the MBC (16386); the two
                // must never stream to one MBC, and Windows keeps them from it this way.
                var v1 = System.Diagnostics.Process.GetProcessesByName("MoogControl");
                Console.Error.WriteLine($"A port the daemon needs is taken ({taken.Message}); MBC host port {host.Port}, " +
                                        $"client port {port}. " + (v1.Length > 0
                                            ? $"v1's MoogControl.exe is running (pid {string.Join(", ", v1.Select(p => p.Id))}): it uses the same MBC port."
                                            : "No v1 MoogControl.exe is running."));
                fakeMbc?.Dispose();
                return ExitPortTaken;
            }

            using var daemon = started;

            // Every thread catches what it can; this leaves the cause of anything that
            // gets through in events.log before the process ends (Fable's M3).
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                daemon.NoteUnhandled(e.ExceptionObject);
                Console.Error.WriteLine($"Unhandled exception, the daemon ends: {e.ExceptionObject}");
            };

            int interrupts = 0;
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                if (Interlocked.Increment(ref interrupts) == 1) daemon.RequestShutdown("Ctrl+C");
                else daemon.DropStream();
            };

            // Closing the window, logging off and shutting down: the same request, within
            // the seconds Windows gives (Fable's S8).
            if (!ConsoleClose.Install(daemon))
                Console.Error.WriteLine("Closing this window will end the daemon at once, without parking: " +
                                        "Windows did not take the handler.");

            // Unity asks through the instance's event (DaemonInstance.RequestShutdown): it
            // starts the daemon without a window, and the one client place may be taken.
            // The same request as the first Ctrl+C; asking twice does not drop the stream.
            var shutdownWatcher = new Thread(() =>
            {
                try
                {
                    instance.ShutdownRequested.WaitOne();
                    daemon.RequestShutdown("a request through DaemonInstance.RequestShutdown");
                }
                catch (Exception)
                {
                    // The handle closed as the process ends: nothing left to ask.
                }
            })
            { IsBackground = true, Name = "motion-shutdown-request" };
            shutdownWatcher.Start();

            Console.WriteLine($"Simph.Motion: clients on 127.0.0.1:{daemon.ClientPort}, log {Path.GetFullPath(folder)}");
            if (runSeconds.HasValue)
            {
                using var timer = new Timer(_ => daemon.RequestShutdown("--run-seconds"), null, TimeSpan.FromSeconds(runSeconds.Value), Timeout.InfiniteTimeSpan);
                daemon.WaitUntilStopped();
            }
            else
            {
                daemon.WaitUntilStopped();
            }

            fakeMbc?.Dispose();
            return daemon.Failure == null ? 0 : ExitFailed;
        }

        /// <summary>"pid 1234, started 18:02:11", for each other Simph.Motion process, so the clone can be found and closed.</summary>
        private static string DescribeOtherDaemons()
        {
            int self = Environment.ProcessId;
            var others = System.Diagnostics.Process.GetProcessesByName("Simph.Motion")
                .Where(p => p.Id != self)
                .Select(p => $"pid {p.Id}, started {p.StartTime:HH:mm:ss}")
                .ToList();

            // The lock is held but no process by this name: a daemon started under another exe name, or one exiting just now.
            return others.Count > 0 ? string.Join("; ", others) : "no Simph.Motion process found by name";
        }
    }
}
