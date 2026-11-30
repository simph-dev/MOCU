# Analysis tools

The code behind the calibrations in `config/calibrations/`: it reads probe logs and
fits or checks the platform's model. These are analysis scripts written during the
measurements of November 2026, kept as they were run, so that a calibration can be
re-derived from its logs on any machine.

The logs themselves are not in git (about 1.75 GB per hour of platform time). Each
calibration file lists the log folders it was fitted on, with the SHA-256 of each
CSV, so a copy of the logs from elsewhere can be checked before fitting.

Each tool takes the folder that holds the run folders as its first argument:

```
dotnet run --project tools/drivefit -c Release -- <probe-logs> causal
dotnet run --project tools/legcheck -c Release -- <probe-logs>
dotnet run --project tools/tilt -c Release -- <probe-logs>
```

- `drivefit` fits the drive model (lag and the share of a command arriving at once)
  from what was sent and the pose the MBC reported. Mode `causal` produced
  `2026-11-25-drive`; the other modes were steps of the investigation.
- `legcheck` compares the MBC's own leg lengths with ours for its reported pose, and
  produced `2026-11-25-legs` (retracted joint length, rotation signs).
- `tilt` prints the platform's rotation during each movement.

The runs each tool uses are picked by the date and the name of their folder, as the
calibration files record. `Lab.cs` gives the tools the rig setup and calibrations
from `config/`, the same files the probe reads.

The calibrations of 2026-11-25 were fitted with earlier copies of `drivefit` and
`legcheck`, built against commit `a17683a1`; their files give the SHA-256 of those
sources. Run against the same logs, the copies here give the same numbers.
