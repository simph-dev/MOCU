# Simph.MotionLink

Both ends of the link between Unity and the motion daemon `Simph.Motion`: the TCP client,
the frames it reads and writes, and the writer and reader of the telemetry ring. The
formats themselves (the messages, the ring's layout) are in `Simph.Core.MotionProtocol`;
this is the I/O around them, which Core does not do.

Like Core, it is compiled twice from these sources: by the .NET SDK
(`Simph.MotionLink.csproj`, for the daemon, the console client and the tests) and by
Unity through `Simph.MotionLink.asmdef`, as the local package `com.simph.motionlink`.
Hence netstandard2.1, C# 9 and no nullable annotations.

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
  Unity: outside Unity's Windows job, in a console window of its own, inheriting none of
  Unity's handles. Unity Editor runs inside a job it inherits from Unity Hub, and a
  process started with `Process.Start` joins it; from a job that kills its processes when
  it closes, such a daemon died with its parent, while one started by `DaemonLauncher`
  kept running (both measured 2026-11-30 with the simulated MBC). `LeftStartersJob` is
  false only if the job forbids leaving; the daemon then also writes in the second line of
  its `events.log` whether its job would kill it. The menu `Simph > Motion daemon` in the
  Unity project (`Assets/Simph/Editor/MotionDaemonMenu.cs`) uses both; from it, on
  2026-12-01, the daemon left Unity's job and outlived the Editor.
- `DaemonInstance.RequestShutdown()` asks the running daemon to do what Ctrl+C in its
  window does: park the platform if it is up, then exit. It goes through a named event
  next to the lock, not through a client connection: the daemon takes one client at a
  time, and that one may be the game in Play mode, or hung. It returns at once; false if
  no daemon takes the request.
- `new MotionClient()` connects to `127.0.0.1:47210` and starts a heartbeat every 100 ms
  on a timer of its own, so a slow frame or a scene load does not look like a lost client.
  Each frame, `Received.TryTake` drains what the daemon said; `LastStatus` is the latest
  state for the control panel.
- `TelemetryRingReader.TryOpen(TelemetryRing.DefaultName, out reason)` opens the ring
  (null with a reason while no daemon runs); `ReadNew(list)` once per frame hands over
  every slot since the last call.

`DaemonInstance.IsRunning` and `DaemonLauncher.Start` have run inside Unity's Mono (the
menu, 2026-12-01); `RequestShutdown`, `MotionClient` and the ring reader have not yet. The
tests run all of them on .NET.
