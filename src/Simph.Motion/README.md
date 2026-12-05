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
the first one's process id and exits with code 3. Without the lock, a second daemon got
in the first one's way and then died on the taken client port (measured 2026-11-30 with
the simulated MBC). Exit codes: 0 done, 2 bad arguments or rig setup, 3 another daemon
runs, 4 the daemon failed (`events.log` says where).

Unity starts it through `DaemonLauncher` (`src/Simph.MotionLink`): outside Unity's
Windows job, so that it outlives the Editor, and without a window. A window could be
closed, and closing one ends the daemon at once without parking: 23 ms in a classic
console window, 56 ms in Windows Terminal, nothing in `events.log`, the simulated
platform left up (2026-12-01). Until the Unity side starts it by itself, the menu
`Simph > Motion daemon` in the Unity project starts the Debug build in `build/` (the path
Windows Firewall already admits) with its logs in the repository's `motion-logs/`.
Windows does not let a build replace the exe while it runs.

It lives as long as Unity does:

- `Simph > Motion daemon > Stop`, and Unity quitting, ask it through
  `DaemonInstance.RequestShutdown` (a named event next to the lock) to do what the first
  Ctrl+C does when it runs in a console: park the platform if it is up, back to neutral
  first, then exit. With the simulated MBC, from 13 cm off neutral, it was parked and
  gone 8.6 s after the request (2026-12-01).
- If Unity is gone without asking (a crash), the platform parks after 10 s without a
  client, and once it has been down with no client for a minute (`--idle-exit`, 0 for
  never) the daemon leaves by itself.
- A shutdown waits for the park. If the MBC has been silent for 5 s it cannot park
  through it and leaves the platform to the MBC's own timeout, and says so; past 120 s
  it stops waiting whatever the reason.

While it runs, the loop's spin wait takes one logical processor whether or not the
platform is up (0.999 CPU-seconds per second with the simulated MBC, parked).

Clients connect to `127.0.0.1:47210` (`--port`). The first run of a new build path asks
Windows Firewall to admit the MBC's UDP replies; until someone allows it, the daemon
reports `NoMachine`.

Anything that can move the platform runs only once the developer has confirmed that the
MBC is up and the chair and room are empty (see the repository's CLAUDE.md). The daemon
on its own, with no client, never engages.

## What each run writes

A folder under `motion-logs/` per run:

- `run.json`: the build, the MBC, the calibrations, the columns of the files, and
  `originNs`, the moment on the machine's shared clock that every `*_s` column and every
  `tS` counts from. Unity's timestamps are on the same clock, so frames and platform can
  be laid side by side.
- `events.log`: one JSON object per line for every request, reply, change of state,
  movement check, fault word, problem and failure: `wall`, `tNs` (shared clock), `tS`,
  `kind`, `text`, and for a message the same object that went over the wire.
  `pandas.read_json(path, lines=True)` reads it.
- `sent.csv.gz` and `received.csv.gz`: every packet each way, from the daemon's start to
  its end, parked or not, in the probe's CSV format. The loop puts each packet in a
  queue in memory; a thread of its own takes the queue every 20 ms and compresses it, and
  once a second the compressed batch goes to Windows in one write. A daemon killed
  outright loses at most the last second, and its `.gz` files lack their closing block:
  read them with a reader that takes what is there (see `tools/README.md`).

A disk that fails stops the files, not the daemon: the platform may be up. The status
then carries the problem, and `events.log` says it once. The same happens, with the
files closed properly, once the log drive is down to 5 GB free (`logs` in
`config/rig-setup.json`); `events.log` goes on, a few kilobytes an hour. The whole stream
is about 90 KB/s compressed with the platform up (measured on the runs of 2026-11-30) and
64 KB/s parked (measured on the platform over a minute, 2026-12-06): about 2 GB for eight
hours of which six are parked.

A daemon whose MBC port is taken exits with code 5 and says so: v1's `MoogControl.exe`
binds the same host port (16386), so the two cannot stream to the MBC at once.

## The protocol

One JSON object per line, UTF-8, by `MessageJson` in `src/Simph.MotionLink`; the
message classes are in `Simph.Core.MotionProtocol`. Field names carry their units
(`durationSeconds`, `t0Ns`, `surgeM`, `rollRad`). Each side's first message is `Hello`
with its protocol number (now 2); a side that finds another number closes and says why,
so a daemon and a Unity built from different sources never misread each other. The
daemon's Hello also says what it drives, "simulated MBC" or the platform's name and
address, so a panel can say plainly whether a press moves the platform. The
client's end is `MotionClient`; it sends a heartbeat every 100 ms from a timer of its own.

| client sends | the daemon answers |
|---|---|
| `Engage` | status `Engaging`, then `Holding` (12-12.7 s on this machine), or `Refused` |
| `Prepare {id, from, to, duration, sigmas}` | `Prepared` once compensated and checked frame by frame, or `Refused` with the reason |
| `Start {id, T0}` | `Started` with T0 moved up to the 1 ms grid, or `Refused` (not prepared, wrong start pose, T0 under 20 ms ahead, the MBC's last reply over 100 ms old) |
| `Stop` | a movement under way finishes and the platform holds; one whose T0 has not come is cancelled |
| `Park` | status `Parking`: back to neutral first if the platform is elsewhere, then Disengage; after the movement under way, if any |

Which requests each state takes is one table, `RequestRules` in Core; the daemon refuses
by it, and the control panel can grey out its buttons by it. After every movement the
daemon sends `MovementDone`: when the platform covered 10, 50 and 90% of the way, its
bend off the straight line, its end error, and how far the reported pose was from the
platform model's prediction.

The status goes on every change, every 10 ms while the platform may be up and every
100 ms while it is down. Besides the state it carries the pose commanded, the pose the
MBC reports (about 107 ms behind), how old the MBC's last reply is, and the loop since
the last status: slots sent, slots dropped, replies received, and the latest a command
left after its slot. Unity draws the platform and the loop's dashboard from it.

## What it does on its own

- Client lost (connection closed, or no heartbeat for 0.5 s): a movement under way
  finishes, a pending start is cancelled, nothing new starts, and after 10 s without the
  client the platform parks. A client that comes back within the 10 s keeps it up. A
  client counts as there only once it has said Hello in this protocol. A process that
  dies has its connection closed by Windows, and the daemon reads that at once: a killed
  console client was counted lost 0.37 s after the kill command (2026-12-06). The
  heartbeat is for the case a closed connection cannot show, a client hung with it open.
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
- The MBC's program not listening yet (the daemon started first): the daemon keeps
  sending and hears it as soon as it answers. Socket errors either way are counted and
  reported once a second, not thrown (on loopback, 2026-12-01: before this, an MBC that
  came up after the daemon was never heard).

When a part of the daemon fails, the comment at the top of `MotionDaemon` says what
follows for each thread: the loop's own failure stops the stream (the MBC parks on its
timeout), a fault of the client listener asks for a shutdown that parks first, a failed
movement check is reported for that movement, and a failed return leaves the park to the
MBC.

The decisions live in `MotionService`, a class with no sockets or threads, tested
millisecond by millisecond against `SimulatedMbc`; `MotionDaemonTests` run the whole
daemon against `FakeMbcServer` over UDP.
