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

## The daemon's logs

`Simph.Motion` writes `sent.csv.gz` and `received.csv.gz` in the probe's columns, with
`run.json` beside them (`originNs`, the shared-clock moment the `*_s` columns count
from) and `events.log` as JSON lines. A daemon that was killed outright leaves its
`.gz` files without their closing block; everything up to the last second is there,
but Python's `gzip` and `pandas.read_csv` stop with "Compressed file ended before the
end-of-stream marker was reached". Read such a file with a decompressor that takes
what there is. On a daemon killed five seconds into a run (2026-12-06, Python 3.13,
pandas 3.1), this read 4036 rows of each file, up to 4.06 s:

```python
import io, zlib, pandas as pd

def read_gz_csv(path):
    data = zlib.decompressobj(16 + zlib.MAX_WBITS).decompress(open(path, "rb").read())
    text = data.decode("utf-8")
    return pd.read_csv(io.StringIO(text[: text.rfind("\n") + 1]))   # drop a half-written last row

events = pd.read_json("events.log", lines=True)
```

The calibrations of 2026-11-25 were fitted with earlier copies of `drivefit` and
`legcheck`, built against commit `a17683a1`; their files give the SHA-256 of those
sources. Run against the same logs, the copies here give the same numbers.
