# Simph.Motion

The motion daemon: the one process that moves the platform. It streams commands to the
MBC at 1 kHz, takes movements from one client (Unity, or the console client) over
loopback TCP, checks each movement before it can start, and holds or parks the platform
by itself when the client goes away. It is a separate process so that Unity's garbage
collector, a breakpoint or a crash in the Editor cannot stop the stream while someone
sits in the chair.

## Running

```
Simph.Motion                        the platform, as config/rig-setup.json describes it
Simph.Motion --fake-mbc             a simulated MBC on loopback, nobody near the platform
Simph.Motion client                 console client: engage, park, stop, move, back, wait, status, quit
```

One daemon runs per machine. It takes the lock `Global\Simph.Motion` before it touches
anything and holds it until it exits; a second daemon, with the simulated MBC too, prints
the first one's process id and exits with code 3. Without the lock, a second daemon
rewrote the telemetry ring's header under the first one and then died on the taken client
port (measured 2026-11-30 with the simulated MBC). Exit codes: 0 done, 2 bad arguments or
rig setup, 3 another daemon runs.

Unity starts it through `DaemonLauncher` (`src/Simph.MotionLink`), outside Unity's
Windows job, so that it outlives the Editor; the second line of `events.log` says whether
the daemon sits in a job that would kill it when the job closes. Until the Unity side
starts it by itself, the menu `Simph > Motion daemon` in the Unity project starts the
Debug build in `build/` (the path Windows Firewall already admits) with its logs in the
repository's `motion-logs/`. Windows does not let a build replace the exe while it runs.
Started from that menu on 2026-12-01, the daemon logged "not in a job" and kept running
after Unity closed.

It runs until asked to stop: `Simph > Motion daemon > Stop` in Unity
(`DaemonInstance.RequestShutdown`, a named event the daemon waits on) or Ctrl+C in its
window. Both park the platform first if it is up; with the simulated MBC, from 13 cm
off neutral, the daemon was back at neutral, parked and gone 8.6 s after the request.
Closing the window instead ends it at once without parking: 23 ms in a classic console
window, 56 ms in Windows Terminal, nothing in `events.log` (simulated MBC, 2026-12-01).
Started through `DaemonLauncher`, as Unity starts it, its window opens in Windows
Terminal on this machine. While it runs,
the loop's spin wait takes one logical processor whether or not the platform is up
(0.999 CPU-seconds per second with the simulated MBC, parked).

Clients connect to `127.0.0.1:47210` (`--port`). Each run writes a folder under
`motion-logs/`: `events.log` always (requests, replies, changes of state, the check after
each movement), and `sent.csv.gz` / `received.csv.gz` while the platform is powered, in
the probe's CSV format. Ctrl+C parks the platform if it is up and exits once it is down;
a second Ctrl+C drops the stream, and the MBC parks by itself after its timeout.

The first run of a new build path asks Windows Firewall to admit the MBC's UDP replies;
until someone allows it, the daemon reports `NoMachine`.

Anything that can move the platform runs only once the developer has confirmed that the
MBC is up and the chair and room are empty (see the repository's CLAUDE.md). The daemon
on its own, with no client, never engages.

## The protocol

Frames are a 4-byte length and a body encoded by `Simph.Core.MotionProtocol.MessageCodec`,
which Unity compiles too. The client's end is `MotionClient` in `src/Simph.MotionLink`,
the package Unity uses; it sends a heartbeat every 100 ms from a timer of its own.

| client sends | the daemon answers |
|---|---|
| `Engage` | status `Engaging`, then `Holding` (12-12.7 s on this machine), or `Refused` |
| `Prepare {id, from, to, duration, sigmas}` | `Prepared` once compensated and checked frame by frame, or `Refused` with the reason |
| `Start {id, T0}` | `Started` with T0 moved up to the 1 ms grid, or `Refused` (not holding, not prepared, wrong start pose, T0 under 20 ms ahead) |
| `Stop` | a movement under way finishes and the platform holds; one whose T0 has not come is cancelled |
| `Park` | status `Parking`: back to neutral first if the platform is elsewhere, then Disengage; after the movement under way, if any |

After every movement the daemon sends `MovementDone`: when the platform covered 10, 50
and 90% of the way, its bend off the straight line, its end error, and how far the
reported pose was from the platform model's prediction. It also sends its status on
every change and every 100 ms. Which requests each state accepts is written on the
values of `ServiceState`.

## Telemetry ring

Every pass of the loop also writes one 144-byte record into the shared memory
`Simph.Motion.Telemetry` (`Simph.Core.MotionProtocol.TelemetryRing` has the layout): the
pose sent, the MBC's latest reply and pose, its fault words, the daemon's state and the
movement under way. 65 536 records, 65.5 s. Unity drains it once per frame with
`TelemetryRingReader.ReadNew` from `src/Simph.MotionLink`; a reader more than a ring
behind is told how many it lost, and a restarted daemon is noticed.

## What it does on its own

- Client lost (connection closed, or no heartbeat for 0.5 s): a movement under way
  finishes, a pending start is cancelled, nothing new starts, and after 10 s without the
  client the platform parks. A client that comes back within the 10 s keeps it up.
- Park or Stop while rising: Disengage at once; the MBC obeys it in STANDBY (measured
  2026-11-29).
- The MBC faults or parks by itself: the movement is reported incomplete and the daemon
  waits for READY.
- State 0x8 ("Fault 1") for about a second at the end of a park is the normal end of
  every park on this machine; the daemon waits through it for READY and reports no fault.
- The MBC's latched fault words are not acted on (the daemon follows the MBC's state),
  but every change of them goes to `events.log`. Word 1 bit 28 (`0x10000000`, RTH
  Battery Low in CDS7330 Rev C) came up once, at the end of a park that interrupted a
  rise, and cleared at READY (2026-11-30).
- Any park from away from neutral (Park, a lost client, a shutdown) first brings the
  platform back to neutral with a movement of the daemon's own, compensated and checked
  like any other, at least 2 s long and no faster than 0.25 m/s² and 15 °/s² at peak
  (2.13 s from 13 cm), and only then sends Disengage. Left to itself, the MBC parks from
  where the platform is by sending each leg home on its own: from 13 cm on 2026-11-30
  the legs arrived one after another over 2.6 s, in the order of their distance, and the
  platform turned by up to 1.46° of yaw and 0.45° of pitch on the way. If the return is
  not ready within 1 s, the MBC is left to park as before.
- A platform found engaged when the daemon starts is parked from where it is, by the
  MBC as before: the daemon did not command that pose and does not move from it on its
  own.

The decisions live in `MotionService`, a class with no sockets or threads, tested
millisecond by millisecond against `SimulatedMbc`; `MotionDaemonTests` run the whole
daemon against `FakeMbcServer` over UDP.
