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
runs, 4 the daemon failed (`events.log` says where), 5 the MBC's or the client port is
taken (by v1's MoogControl, for one).

Unity starts it through `DaemonLauncher` (`src/Simph.MotionLink`): outside Unity's
Windows job, so that it outlives the Editor, and without a window. A window can be
closed, and Windows gives a process 5 s after that, as at logoff and shutdown. Closing
one used to end the daemon at once: 23 ms in a classic console window, 56 ms in Windows
Terminal, nothing in `events.log`, the simulated platform left up (2026-12-01). Now
(`ConsoleClose`) the window closing, a logoff and a shutdown ask for the same park as
the first Ctrl+C and wait up to 4 s for it; then the stream drops and the MBC parks by
itself after its timeout. With the simulated MBC (2026-12-08): parked, the daemon was
gone 40 ms after the window closed, its exit logged; engaged, the park began and the
stream dropped at 4.0 s. On the platform, chair empty (2026-12-10): engaged at neutral,
the MBC was parking 2 ms after the window closed, and the platform had come down 213 of
its 220 mm when the stream dropped at 4.0 s; held 13 cm off neutral, the return to
neutral took 2.13 s, and the platform had come down 125 mm at 4.0 s. The MBC finished
both parks by itself and was Ready with no fault a minute later; what it did after the
stream dropped was not recorded. `AppRoot` starts it through `DaemonConnection` when a
scene with it plays, and the menu `Simph > Motion daemon` starts it by hand. In the
Editor both start the Debug build in `build/` (the path Windows Firewall already admits)
with its logs in the repository's `motion-logs/`.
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
with its protocol number (now 3); a side that finds another number closes and says why,
so a daemon and a Unity built from different sources never misread each other.

The daemon speaks first. Its Hello says what it drives: `simulated` true or false, and
"simulated MBC" or the platform's name and address in words. Then `Rig`: the neutral
pose, the limits per axis and per leg and the longest movement, the platform model (the
MBC's filter, the drive's lag and share, the leg geometry, the frame), the calibrations
in use with their hashes, the daemon's run folder and the `originNs` of its files. These
come from the daemon's own `rig-setup.json`, so the engine can check a session against
the same numbers without a copy of them. The client says its Hello only after both, and
a client that asked for the other machine leaves before it: `DaemonConnection` with
`simulated: true` never drives the platform, and the daemon never counts it as a
client. The client's end is `MotionClient`; it sends a heartbeat every 100 ms from a
timer of its own.

| client sends | the daemon answers |
|---|---|
| `Engage` | status `Engaging`, then `Holding` (12-12.7 s on this machine), or `Refused` |
| `Prepare {id, from, to, duration, sigmas}` | `Prepared` once compensated and checked frame by frame, with the checks' warnings (within a fifth of a limit; also in `events.log`), or `Refused` with the reason |
| `Start {id, T0}` | `Started` with T0 moved up to the 1 ms grid, or `Refused` (not prepared, wrong start pose, T0 under 20 ms ahead, the MBC's last reply over 100 ms old) |
| `Stop` | a movement under way is braked to rest (below) and the platform holds where it stopped; one whose T0 has not come is cancelled |
| `Park` | status `Parking`: back to neutral first if the platform is elsewhere, then Disengage; a movement under way is braked to rest first |

Every prepared movement ends in `Started` or `Dropped` with the reason: Stop, Park, a
newer Prepare, a fault or a park of the MBC's own, a lost client. A prepared movement
lives only while the platform holds or moves, so one from before a fault cannot be
started after the next Engage. One dropped because the client's connection closed is
told to the next client that connects, since the reply would have gone nowhere.

Which requests each state takes is one table, `RequestRules` in Core; the daemon refuses
by it, and the control panel can grey out its buttons by it. After every movement the
daemon sends `MovementDone`: whether it was completed or stopped, the pose it ended at,
when the platform covered 10, 50 and 90% of the way, its bend off the straight line, its
end error, and how far the reported pose was from the platform model's prediction.
They come from the MBC's replies from T0 to 500 ms after the movement's table, or to the
first command that moves the platform elsewhere or parks it, if that is sooner: a park's
return to neutral once began 40 ms after a brake ended, and measured as part of the
brake it made 3.74 mm of end error (2026-12-10).

### Stopping a movement under way

Stop, Park and a lost client brake the movement under way instead of letting it finish
(the developer's decision of 2026-12-07). From a brake point 500 ms ahead, each axis
follows a quartic to rest that matches the movement's position, speed and acceleration
there, so the platform stays on the movement's straight line and the command has no
step. The brake takes the shortest time from 1 to 3 s whose acceleration keeps within
the return to neutral's limits (0.25 m/s^2, 15 deg/s^2). It is compensated and checked
frame by frame on the thread pool like any movement, and swapped in only if it is
ready at least two frames before the brake point: up to then its table is the
movement's own. The movement finishes as planned instead when that is sooner (a 1 s
stimulus always), when it accelerates harder than those limits at the brake point,
or when the brake is not ready in time. `events.log` has a line for each brake with
how long it took to prepare: 43-45 ms for a 2.4 s brake against the fake MBC.

On the platform, chair empty (2026-12-10): a 6 s movement of 13 cm stopped at 2 s and a
4 s one parked at 1.2 s. Both brakes took 1 s, were prepared in 72 and 48 ms, and left
no step in the command where they were spliced in. The platform's peak deceleration in
them was 0.075 and 0.111 m/s^2 (averaged over 51 ms; the command's was 0.073 and 0.114),
it stayed within 0.05 mm of the movement's straight line, and after the first brake it
came to rest 0.05 mm from where the brake ended.

The status goes on every change, every 10 ms while the platform may be up and every
100 ms while it is down. Besides the state it carries the pose commanded, the pose the
MBC reports (about 107 ms behind), how old the MBC's last reply is, and the loop: slots
sent, slots dropped and replies received since the daemon began, and the latest a
command left after its slot over the last whole second. Unity draws the platform and the
loop's dashboard from it, taking the rates from two statuses about a second apart.
Both ends keep only the latest status: the daemon never queues a second one behind one
not yet written, and the client keeps it apart from the replies, so a client that stops
reading for a while (the Editor paused) finds the present, not a backlog.

## What it does on its own

- Client lost (connection closed, or no heartbeat for 0.5 s): a movement under way is
  braked to rest, a pending start is cancelled, nothing new starts, and after 10 s
  without the client the platform parks. A client that comes back within the 10 s keeps
  it up. A client counts as there only once it has said Hello in this protocol. A process that
  dies has its connection closed by Windows, and the daemon reads that at once: a killed
  console client was counted lost 0.37 s after the kill command (2026-12-06). The
  heartbeat is for the case a closed connection cannot show, a client hung with it open.
- Park or Stop while rising: Disengage at once; the MBC obeys it in STANDBY (measured
  2026-11-29).
- The MBC faults or parks by itself: the movement is reported incomplete and the daemon
  waits for READY.
- State 0x8 ("Fault 1") for about a second at the end of a park is the normal end of
  every park on this machine; the daemon waits through it for READY and reports no fault.
- Between the service and the socket, `StepGuard` checks every pose while the MBC is
  ENGAGED: a step larger than any checked movement may take (two frames of the axis's
  top speed: 1 mm on surge and sway, 0.6 mm on heave) is not sent. The guard holds the
  last pose it let through until the MBC is READY, the reason goes to `events.log`, and
  the service disengages at once, so the MBC parks from there. No path in the service
  makes such a step today; the guard is for the day a change does.
- A park not ended in 60 s (the MBC gives itself 40): status `NotParked`, "the platform
  did not park; check the MBC". Disengage goes on for as long as the MBC reports itself
  up, and the daemon is `Ready` once it parks. It takes no request meanwhile.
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
