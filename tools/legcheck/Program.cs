using System.Globalization;
using Simph.Core.Geometry;
using Simph.Core.Platform;

// Compares the MBC's own leg lengths (stroke from fully retracted) with the leg
// lengths HexapodGeometry gives for the MBC's own DOF feedback, over the runs of
// 2026-11-25 evening that carry both. Also correlates the actuator data words with
// the stroke's speed and acceleration.

var root = args[0];
var runs = Directory.GetDirectories(root).Where(d => Path.GetFileName(d).StartsWith("2026-11-25_1") && Path.GetFileName(d).Contains("feedbackD0") && Path.GetFileName(d).Contains("move")).OrderBy(d => d).ToList();
var ci = CultureInfo.InvariantCulture;

var rows = new List<(string run, double t, Pose6 pose, double[] stroke, double[] act0, double[] act1)>();
foreach (var run in runs)
{
    foreach (var line in File.ReadLines(Path.Combine(run, "received.csv")).Skip(1))
    {
        var f = line.Split(',');
        if (f.Length < 42 || f[18] == "" || f[4] != "Engaged") continue;
        double D(int i) => double.Parse(f[i], ci);
        var pose = new Pose6(roll: D(15), pitch: D(16), yaw: D(17), surge: D(12), sway: D(13), heave: D(14));
        rows.Add((Path.GetFileName(run).Substring(0, 19), D(2), pose,
            Enumerable.Range(0, 6).Select(i => D(18 + i)).ToArray(),
            Enumerable.Range(0, 6).Select(a => D(24 + 3 * a)).ToArray(),
            Enumerable.Range(0, 6).Select(a => D(25 + 3 * a)).ToArray()));
    }
}
Console.WriteLine($"{runs.Count} runs, {rows.Count} engaged replies with legs");

var geo = Lab.Setup.Model.LegGeometry;
var joint = rows.Select(r => geo.LegLengths(r.pose)).ToArray();

// Which of our legs is which MBC actuator: for each MBC leg, the our-leg whose
// length tracks its stroke best (smallest spread of the difference).
Console.WriteLine("\nspread (max-min) of joint length minus stroke, um; rows = MBC actuator A..F, cols = our leg 0..5");
var map = new int[6];
for (int m = 0; m < 6; m++)
{
    var spreads = new double[6];
    for (int o = 0; o < 6; o++)
    {
        var d = rows.Select((r, k) => joint[k][o] - r.stroke[m]).ToArray();
        spreads[o] = (d.Max() - d.Min()) * 1e6;
    }
    map[m] = Array.IndexOf(spreads, spreads.Min());
    Console.WriteLine($"  {(char)('A' + m)}: " + string.Join(" ", spreads.Select(s => s.ToString("F0").PadLeft(7))) + $"   -> our leg {map[m]}");
}

Console.WriteLine("\nper actuator, with that mapping: offset (retracted joint length), rms and spread of the residual, and its fit against pose");
for (int m = 0; m < 6; m++)
{
    int o = map[m];
    var d = rows.Select((r, k) => joint[k][o] - r.stroke[m]).ToArray();
    double mean = d.Average();
    double rms = Math.Sqrt(d.Select(x => (x - mean) * (x - mean)).Average());
    Console.WriteLine($"  {(char)('A' + m)} (leg {o}): offset {mean:F6} m, rms {rms * 1e6:F1} um, spread {(d.Max() - d.Min()) * 1e6:F1} um");
}

// Residual by run and heading at the far end of travel: mean over replies more than 12 cm away from neutral.
Console.WriteLine("\nresidual (joint - stroke - offset) in um, by run: at neutral / at the far end");
var offsets = Enumerable.Range(0, 6).Select(m => rows.Select((r, k) => joint[k][map[m]] - r.stroke[m]).Average()).ToArray();
foreach (var g in rows.Select((r, k) => (r, k)).GroupBy(x => x.r.run))
{
    string Res(Func<Pose6, bool> where)
    {
        var sel = g.Where(x => where(x.r.pose)).ToList();
        if (sel.Count == 0) return "-";
        return string.Join(" ", Enumerable.Range(0, 6).Select(m => (sel.Average(x => joint[x.k][map[m]] - x.r.stroke[m] - offsets[m]) * 1e6).ToString("F0").PadLeft(5)));
    }
    double R(Pose6 p) => Math.Sqrt(p.Surge * p.Surge + p.Sway * p.Sway);
    Console.WriteLine($"  {g.Key}: {Res(p => R(p) < 0.002)}   |   {Res(p => R(p) > 0.128)}");
}

// Rotation sign variants: does flipping roll/pitch/yaw in the pose before the geometry reduce the residual?
Console.WriteLine("\nrms of residual (um, all actuators) with rotation signs flipped before the geometry:");
foreach (var (sr, sp, sy) in new[] { (1, 1, 1), (-1, 1, 1), (1, -1, 1), (1, 1, -1), (-1, -1, 1), (-1, -1, -1) })
{
    double total = 0; int n = 0;
    var off = new double[6];
    var js = rows.Select(r => geo.LegLengths(new Pose6(r.pose.Roll * sr, r.pose.Pitch * sp, r.pose.Yaw * sy, r.pose.Surge, r.pose.Sway, r.pose.Heave))).ToArray();
    for (int m = 0; m < 6; m++) off[m] = rows.Select((r, k) => js[k][map[m]] - r.stroke[m]).Average();
    for (int k = 0; k < rows.Count; k++) for (int m = 0; m < 6; m++) { double e = js[k][map[m]] - rows[k].stroke[m] - off[m]; total += e * e; n++; }
    Console.WriteLine($"  roll {sr:+0;-0} pitch {sp:+0;-0} yaw {sy:+0;-0}: {Math.Sqrt(total / n) * 1e6:F2}");
}

// Actuator words against stroke speed and acceleration (central differences over 2 ms, per run).
Console.WriteLine("\nactuator words: correlation with stroke speed / acceleration, and the slope");
for (int w = 0; w < 2; w++)
{
    for (int m = 0; m < 6; m++)
    {
        var xs = new List<(double v, double a, double y)>();
        foreach (var g in rows.GroupBy(r => r.run))
        {
            var list = g.ToList();
            for (int i = 2; i < list.Count - 2; i++)
            {
                double dt = list[i + 2].t - list[i - 2].t;
                if (dt <= 0 || dt > 0.006) continue;
                double v = (list[i + 2].stroke[m] - list[i - 2].stroke[m]) / dt;
                double a = (list[i + 2].stroke[m] - 2 * list[i].stroke[m] + list[i - 2].stroke[m]) / (dt * dt / 4);
                xs.Add((v, a, w == 0 ? list[i].act0[m] : list[i].act1[m]));
            }
        }
        double Corr(Func<(double v, double a, double y), double> f)
        {
            double mx = xs.Average(f), my = xs.Average(x => x.y);
            double sxy = xs.Sum(x => (f(x) - mx) * (x.y - my)), sxx = xs.Sum(x => (f(x) - mx) * (f(x) - mx)), syy = xs.Sum(x => (x.y - my) * (x.y - my));
            return sxy / Math.Sqrt(sxx * syy);
        }
        double cv = Corr(x => x.v), ca = Corr(x => x.a);
        double slope = xs.Sum(x => x.v * x.y) / xs.Sum(x => x.v * x.v);
        Console.WriteLine($"  word {w} {(char)('A' + m)}: corr speed {cv:F3}, accel {ca:F3}; word/speed {slope:G4}; range {xs.Min(x => x.y):G4}..{xs.Max(x => x.y):G4}; speed range {xs.Min(x => x.v):F3}..{xs.Max(x => x.v):F3}");
    }
}
