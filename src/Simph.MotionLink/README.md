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
- `new MotionClient(port, "Unity")` connects to `127.0.0.1:47210`, says Hello, and starts
  a heartbeat every 100 ms on a timer of its own, so a slow frame or a scene load does not
  look like a lost client. Each frame, `Received.TryTake` drains what the daemon said;
  `LastStatus` is the latest state, with the pose the MBC reports and the loop's counts,
  for the control panel and a platform drawn in the scene. `DisconnectReason` says why
  the connection ended, a daemon of another protocol included.

The menu `Simph > Motion daemon` in the Unity project
(`Assets/Simph/Editor/MotionDaemonMenu.cs`) uses the lock, the launcher and the request
to stop, and asks the daemon to stop when the Editor quits. Started from it on
2026-12-01 (with a window then), the daemon left Unity's job and outlived the Editor.
`DaemonInstance.IsRunning` and `DaemonLauncher.Start` have run inside Unity's Mono;
`RequestShutdown`, `MotionClient` and the JSON have not yet. The tests run all of them on
.NET.
