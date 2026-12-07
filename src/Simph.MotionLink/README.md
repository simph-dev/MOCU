# Simph.MotionLink

Both ends of the link between Unity and the motion daemon `Simph.Motion`: the messages
as lines of JSON (`MessageJson`, `Frames`, `FrameReader`), the TCP client, the one-daemon
lock and the launcher. The message classes themselves are in `Simph.Core.MotionProtocol`,
with `RequestRules`, the table of which request each state takes; their JSON and the I/O
around them are here, which Core does not do.

Like Core, it is compiled twice from these sources: by the .NET SDK
(`Simph.MotionLink.csproj`, for the daemon, the console client and the tests) and by
Unity through `Simph.MotionLink.asmdef`, as the local package `com.simph.motionlink`.
Hence netstandard2.1, C# 9 and no nullable annotations. The JSON library is
Newtonsoft.Json: the NuGet package for the SDK build, and for Unity the package
`com.unity.nuget.newtonsoft-json` 3.2.2, which the project's manifest already has and the
asmdef references as `Newtonsoft.Json.dll`.

## In Unity

The package is added next to Core in `Packages/manifest.json`, with the Editor closed:

```
"com.simph.motionlink": "file:../../src/Simph.MotionLink",
```

Then, from the code that owns the platform (not a panel):

- `DaemonInstance.IsRunning()` says at once whether a daemon is alive: it only looks
  whether the daemon's machine-wide lock exists. Ask it before connecting: on this machine
  a TCP connect to a port nobody listens on takes 2 s to fail (measured 2026-11-30;
  Windows retries), long enough to freeze a frame.
- `DaemonLauncher.Start(exePath, arguments)` starts a daemon that does not depend on
  Unity: outside Unity's Windows job, without a window, inheriting none of Unity's
  handles. Unity Editor runs inside a job it inherits from Unity Hub, and a process
  started with `Process.Start` joins it; from a job that kills its processes when it
  closes, such a daemon died with its parent, while one started by `DaemonLauncher` kept
  running (both measured 2026-11-30 with the simulated MBC). `LeftStartersJob` is false
  only if the job forbids leaving; the daemon then also writes in the second line of its
  `events.log` whether its job would kill it. Without a window, because closing one ended
  the daemon at once with the platform up (2026-12-01).
- `DaemonInstance.RequestShutdown()` asks the running daemon to park the platform if it
  is up, then exit. It goes through a named event next to the lock, not through a client
  connection: the daemon takes one client at a time, and that one may be the game in
  Play mode, or hung. It returns at once; false if no daemon takes the request. Unity
  calls it when it quits; the daemon also leaves by itself once the platform has been
  down with no client for a minute.
- `new MotionClient(port, "Unity", simulated)` connects to `127.0.0.1:47210`, hears the
  daemon's Hello and Rig (within 2 s), says its own Hello, and starts a heartbeat every
  100 ms on a timer of its own, so a slow frame or a scene load does not look like a lost
  client. `Send` queues a message for a writer thread and returns at once, so a daemon
  that stops reading never holds up Unity's main thread; `Dispose` first sends what is
  queued (a Park sent as Play mode ends still arrives), waiting at most half a second
  twice for a daemon that does not read. Given `simulated`, it leaves a daemon that
  drives the other machine before its Hello (`DrivesOtherMachine`). `Rig` is the daemon's platform: neutral, limits, model,
  calibrations, run folder. Each frame, `Received.TryTake` drains the replies and reports;
  the statuses are not among them. `LastStatus` is the latest state, with the pose the
  MBC reports and the loop's counts, for the control panel and a platform drawn in the
  scene; `WaitForStatus` waits for one that matches. `DisconnectReason` says why the
  connection ended, a daemon of another protocol included.

- `new DaemonConnection(startInfo, simulated: ...)` does all of the above for the
  application: starts the daemon if none runs (once; `StartDaemon()` again when asked),
  connects off the main thread, connects again when the connection drops, and once per
  frame `Poll(list)` hands over the replies and takes the latest `Status`. `State` and
  `Reason` say how the link stands, `Daemon` what the daemon drives and `Rig` its
  platform. A daemon of the other machine gives the state `OtherMachine` with the reason,
  and is not tried again until `StartDaemon()`. Unity's `AppRoot` owns one and refuses
  a daemon that does not drive what its `simulatedMbc` says.

## Simph's Unity side

`MOCU-RealisticGraphicsRelated/Assets/Simph/` (architecture D16), apart from v1:

- `Runtime/` (assembly `Simph.Runtime`): `AppRoot`, the composition root, which owns the
  `DaemonConnection` for the life of the application and stops the daemon when a built
  application quits; `MotionDaemonPaths`; and `MotionBenchPanel`, a temporary IMGUI bench
  (link, what the daemon drives in red when it is the platform, state, poses, the loop's
  rate, Engage / Move / Back to neutral / Stop / Park greyed out by `RequestRules`) until
  the UI framework exists.
- `Editor/` (assembly `Simph.Editor`): the menu `Simph > Motion daemon` (start, start with
  the simulated MBC, is it running, stop, show logs; stops the daemon when the Editor
  quits) and `Simph > Motion bench > Open the bench scene`.
- `Scenes/MotionBench.unity`: an AppRoot with the bench and nothing of v1, whose daemons
  use the same MBC port.

Checked on 2026-12-06 in Unity's own Mono: from the bench scene, AppRoot started the
daemon (outside Unity's job), connected, and drove the simulated MBC and then the
platform: Engage, a movement of 13 cm and back (10/50/90% at 287/501/714 ms, bend
0.08 mm, end 0.07 mm), Park; leaving Play mode closed the link, and the menu's Stop ended
the daemon. Not checked yet: the daemon stopping when the Editor quits.
