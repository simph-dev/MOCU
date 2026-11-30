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

- `new MotionClient()` connects to `127.0.0.1:47210` and starts a heartbeat every 100 ms
  on a timer of its own, so a slow frame or a scene load does not look like a lost client.
  Each frame, `Received.TryTake` drains what the daemon said; `LastStatus` is the latest
  state for the control panel.
- `TelemetryRingReader.TryOpen(TelemetryRing.DefaultName, out reason)` opens the ring
  (null with a reason while no daemon runs); `ReadNew(list)` once per frame hands over
  every slot since the last call.

Neither has been run inside Unity's Mono yet; the tests run both on .NET.
