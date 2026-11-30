// Fits linear drive models, the same for every leg, from MoogProbe logs, and
// checks the rotation signs. Input of the drives = the MBC trajectory filter's
// output (law known exactly), run on what was sent, turned into leg lengths.
// Output = the feedback pose in the replies, turned into leg lengths.
// Modes: (none) fit; start; perrun; tilt; ab <name prefix>; convention.
// NOTE: the convention mode was first run before HexapodGeometry's roll and pitch were
// reversed (2026-11-25); its output then reads against the old signs.
using System.Globalization;
using System.Numerics;
using Simph.Core.Geometry;
using Simph.Core.Motion.Compensation;
using Simph.Core.Platform;

var root = args[0];
var geo = Lab.Setup.Model.LegGeometry;
var runs = Directory.GetDirectories(root).Where(d => d.Contains("_move-")).OrderBy(d => d)
    .Select(d => Run.Load(d, geo)).ToList();

foreach (var r in runs)
    Console.WriteLine($"{r.Name,-70} moves {r.Moves.Count}  T {r.DurationS:F2}");

if (args.Length > 1 && args[1] == "start")
{
    // Along-path displacement in um around the start of each run's first movement.
    foreach (var r in runs.Take(4).Concat(runs.Skip(15)))
    {
        Console.WriteLine(r.Name);
        foreach (int m in new[] { 0, 1 })
        {
            int s = r.Moves[m].Start;
            var a = r.Sent[s - 1]; var b = r.Sent[r.Moves[m].End];
            double dx = b.Surge - a.Surge, dy = b.Sway - a.Sway, l = Math.Sqrt(dx * dx + dy * dy);
            double Along(Pose6 p, Pose6 o) => ((p.Surge - o.Surge) * dx + (p.Sway - o.Sway) * dy) / l * 1e6;
            var fb0 = r.Feedback[s - 20];
            Console.WriteLine("   k   sent  filterOut  feedback (um along the path, k = frames from the first changed packet)");
            for (int k = -4; k <= 14; k += 1)
                Console.WriteLine($"  {k,3} {Along(r.Sent[s + k], a),8:F2} {Along(r.FilterOut[s + k], a),8:F2} {Along(r.Feedback[s + k], fb0),8:F2}");
        }
    }
    return;
}

bool IsTrain(Run r) => string.CompareOrdinal(Path.GetFileName(r.Dir), "2026-11-24_17") < 0 && (Environment.GetEnvironmentVariable("TRAIN") != "comp" || r.Name.Contains("lag96"));
var train = runs.Where(IsTrain).ToList();
var test = runs.Where(r => !IsTrain(r)).ToList();

if (args.Length > 1 && args[1] == "ab")
{
    Console.WriteLine("per movement: sideways mm, vertical mm (+ = up), pitch / roll extreme mrad, largest one-frame feedback jump mm (at ms from start)");
    foreach (var r in runs.Where(r => string.CompareOrdinal(r.Name, args[2]) >= 0))
    {
        Console.WriteLine(r.Name);
        for (int m = 0; m < r.Moves.Count; m++)
        {
            int from = r.Moves[m].Start - 1;
            int to = Math.Min(r.Moves[m].End + 900, m + 1 < r.Moves.Count ? r.Moves[m + 1].Start - 50 : r.Sent.Length - 1);
            var o = r.Feedback[from];
            var target = r.Sent[r.Moves[m].End];
            double dx = target.Surge - r.Sent[from].Surge, dy = target.Sway - r.Sent[from].Sway, l = Math.Sqrt(dx * dx + dy * dy);
            double side = 0, up = 0, pitch = 0, roll = 0, jump = 0; int jumpAt = 0;
            for (int i = from; i <= to; i++)
            {
                var p = r.Feedback[i];
                double s = (-(p.Surge - o.Surge) * dy + (p.Sway - o.Sway) * dx) / l;
                if (Math.Abs(s) > Math.Abs(side)) side = s;
                double u = -(p.Heave - o.Heave);
                if (Math.Abs(u) > Math.Abs(up)) up = u;
                if (Math.Abs(p.Pitch - o.Pitch) > Math.Abs(pitch)) pitch = p.Pitch - o.Pitch;
                if (Math.Abs(p.Roll - o.Roll) > Math.Abs(roll)) roll = p.Roll - o.Roll;
                if (i > from)
                {
                    var q = r.Feedback[i - 1];
                    double j = Math.Sqrt(Math.Pow(p.Surge - q.Surge, 2) + Math.Pow(p.Sway - q.Sway, 2) + Math.Pow(p.Heave - q.Heave, 2));
                    if (j > jump) { jump = j; jumpAt = i - r.Moves[m].Start; }
                }
            }
            Console.WriteLine($"  move {m}  side {side * 1000,6:F3}  up {up * 1000,6:F3}  pitch {pitch * 1000,6:F3}  roll {roll * 1000,6:F3}  jump {jump * 1000,6:F3} at {jumpAt}");
        }
    }
    return;
}

if (args.Length > 1 && args[1] == "tilt")
{
    // Rotations (and heave) measured against the leg model's prediction, which
    // was fitted without any rotation data.
    var oldModel = Lags.OneLag(new[] { Math.Log(0.096), 0.0 });
    var newModel = Lags.OneLag(new[] { Math.Log(0.1067), -9.34 });
    Axis[] shown = { Axis.Roll, Axis.Pitch, Axis.Yaw, Axis.Heave };
    static double Extreme(Pose6[] s, Axis a) { double e = 0; foreach (var p in s) if (Math.Abs(p[a]) > Math.Abs(e)) e = p[a]; return e; }
    static double Corr(Pose6[] x, Pose6[] y, Axis a)
    {
        double mx = x.Average(p => p[a]), my = y.Average(p => p[a]), sxy = 0, sxx = 0, syy = 0;
        for (int i = 0; i < x.Length; i++) { double dx = x[i][a] - mx, dy = y[i][a] - my; sxy += dx * dy; sxx += dx * dx; syy += dy * dy; }
        return sxy / Math.Sqrt(sxx * syy);
    }
    Console.WriteLine("extreme value over the movement, rotations in mrad, heave in mm (negative = up); r = correlation with measured");
    foreach (var r in runs.Where(r => r.Name.StartsWith("20-5")))
    {
        Console.WriteLine(r.Name);
        for (int m = 0; m < r.Moves.Count; m++)
        {
            var (meas, pOld) = r.Predict(oldModel, m);
            var (_, pNew) = r.Predict(newModel, m);
            string Row(string label, Pose6[] s, bool withR) => $"   {label,-10}" + string.Join("", shown.Select(a =>
                $"  {a,-5} {Extreme(s, a) * 1000,8:F3}" + (withR ? $" r {Corr(meas, s, a),5:F2}" : "         ")));
            Console.WriteLine($"  move {m}");
            Console.WriteLine(Row("measured", meas, false));
            Console.WriteLine(Row("lag 96", pOld, true));
            Console.WriteLine(Row("lag+lead", pNew, true));
        }
    }
    return;
}

if (args.Length > 1 && args[1] == "convention")
{
    // Which signs of roll, pitch and yaw make the leg model match the measured
    // rotations? Variant bits: 1 roll, 2 pitch, 4 yaw flipped between our
    // geometry and the MBC's DOF. The drive model is lag 106.8 + lead 9.3.
    var lags = Lags.OneLag(new[] { Math.Log(0.1068), -9.3 });
    static string Flip(int v) => ((v & 1) != 0 ? "R" : "-") + ((v & 2) != 0 ? "P" : "-") + ((v & 4) != 0 ? "Y" : "-");
    var withRotations = runs.Where(r => string.CompareOrdinal(Path.GetFileName(r.Dir), "2026-11-24_20-5") >= 0).ToList();
    var totals = new double[8, 2]; var counts = new long[8, 2];
    foreach (var r in withRotations)
    {
        int cls = r.Name.Contains("precomp") ? 1 : 0;
        Console.WriteLine(r.Name);
        for (int v = 0; v < 8; v++)
        {
            var sign = new Pose6((v & 1) != 0 ? -1 : 1, (v & 2) != 0 ? -1 : 1, (v & 4) != 0 ? -1 : 1, 1, 1, 1);
            string line = $"  flip {Flip(v)}";
            double sum = 0; long c = 0;
            for (int m = 0; m < r.Moves.Count; m++)
            {
                var (meas, pred) = r.PredictFlipped(lags, m, sign);
                double ePitch = 0, mPitch = 0, eRoll = 0, mRoll = 0;
                for (int i = 0; i < meas.Length; i++)
                {
                    sum += Math.Pow(pred[i].Pitch - meas[i].Pitch, 2) + Math.Pow(pred[i].Roll - meas[i].Roll, 2) + Math.Pow(pred[i].Yaw - meas[i].Yaw, 2); c++;
                    if (Math.Abs(meas[i].Pitch) > Math.Abs(mPitch)) { mPitch = meas[i].Pitch; ePitch = pred[i].Pitch; }
                    if (Math.Abs(meas[i].Roll) > Math.Abs(mRoll)) { mRoll = meas[i].Roll; eRoll = pred[i].Roll; }
                }
                if (m < 2) line += $"  | m{m} pitch {mPitch * 1000,6:F3}/{ePitch * 1000,6:F3} roll {mRoll * 1000,6:F3}/{eRoll * 1000,6:F3}";
            }
            totals[v, cls] += sum; counts[v, cls] += c;
            Console.WriteLine(line + $"   rms {Math.Sqrt(sum / c) * 1000:F3} mrad");
        }
    }
    Console.WriteLine("rms of roll, pitch, yaw error, mrad: uncompensated runs | compensated runs");
    for (int v = 0; v < 8; v++)
        Console.WriteLine($"  flip {Flip(v)}  {Math.Sqrt(totals[v, 0] / counts[v, 0]) * 1000:F3} | {Math.Sqrt(totals[v, 1] / counts[v, 1]) * 1000:F3}");
    // Measured itself as a reference: the error of predicting no rotation at all.
    return;
}

if (args.Length > 1 && args[1] == "perrun")
{
    // Each run on its own: lag + lead, and the causal fast + slow pair.
    foreach (var r in runs)
    {
        var one = new List<Run> { r };
        var p1 = NelderMead.Minimise(x => Cost(one, Lags.OneLag(x)), new[] { Math.Log(0.1), 0.0 }, 1500);
        var p2 = NelderMead.Minimise(x => Cost(one, Lags.TwoReal(new[] { x[0], x[1], x[2], 0.0 })), new[] { Math.Log(0.012), Math.Log(0.109), 0.88 }, 3000);
        Console.WriteLine($"{r.Name,-62} {Lags.OneLag(p1)}  rms {Rms(one, Lags.OneLag(p1)) * 1e6:F1} | {Lags.TwoReal(new[] { p2[0], p2[1], p2[2], 0.0 })}  rms {Rms(one, Lags.TwoReal(new[] { p2[0], p2[1], p2[2], 0.0 })) * 1e6:F1}");
    }
    return;
}

if (args.Length > 1 && args[1] == "causal")
{
    // The lead model against causal ones with as few parameters: a lag with a
    // share of the input passed straight through, and two lags. Fitted on one
    // day, tested on the other (2026-11-25 adds -16, 0, 90 degrees, 2 s, 10 s).
    var day1 = runs.Where(r => Path.GetFileName(r.Dir).StartsWith("2026-11-24")).ToList();
    var day2 = runs.Where(r => Path.GetFileName(r.Dir).StartsWith("2026-11-25")).ToList();
    var causal = new List<Model>
    {
        new Model("lag + lead", new[] { Math.Log(0.1068), -9.3 }, Lags.OneLag),
        new Model("lag + direct share", new[] { Math.Log(0.1068), 0.087 }, Lags.LagWithDirect),
        new Model("two lags, no delay", new[] { Math.Log(0.018), Math.Log(0.11), 0.87 }, p => Lags.TwoReal(new[] { p[0], p[1], p[2], 0.0 })),
    };
    Console.WriteLine($"day 1: {day1.Count} runs, day 2: {day2.Count} runs");
    var chosen = new List<(Model m, Lags l)>();
    foreach (var m in causal)
    {
        var p1 = NelderMead.Minimise(x => Cost(day1, m.Build(x)), m.Start, 3000);
        var p2 = NelderMead.Minimise(x => Cost(day2, m.Build(x)), m.Start, 3000);
        var l1 = m.Build(p1);
        chosen.Add((m, l1));
        Console.WriteLine($"== {m.Name}");
        Console.WriteLine($"   fitted on day 1: {l1}   rms um day 1 {Rms(day1, l1) * 1e6:F1}, day 2 {Rms(day2, l1) * 1e6:F1}");
        Console.WriteLine($"   fitted on day 2: {m.Build(p2)}   rms um day 2 {Rms(day2, m.Build(p2)) * 1e6:F1}");
    }
    var both = day1.Concat(day2).ToList();
    var pBoth = NelderMead.Minimise(x => Cost(both, Lags.LagWithDirect(x)), new[] { Math.Log(0.1073), 0.092 }, 3000);
    Console.WriteLine($"lag + direct share fitted on both days: {Lags.LagWithDirect(pBoth)}   rms um {Rms(both, Lags.LagWithDirect(pBoth)) * 1e6:F1}");
    double[] lv = { 0.01, 0.10, 0.50, 0.90, 0.99 };
    Console.WriteLine("day 2, ms from command start at 1/10/50/90/99%, bend3d mm; models fitted on day 1");
    foreach (var r in day2)
    {
        Console.WriteLine(r.Name);
        Console.WriteLine($"   {"measured",-22} {Fmt(r.Crossings(null, lv))}");
        foreach (var (m, l) in chosen) Console.WriteLine($"   {m.Name,-22} {Fmt(r.Crossings(l, lv))}");
    }
    return;
}

var models = new List<Model>
{
    new Model("1 lag", new[] { Math.Log(0.096), 0.0 }, Lags.OneLag),
    new Model("1 lag, no delay", new[] { Math.Log(0.096) }, p => Lags.OneLag(new[] { p[0], 0.0 })),
    new Model("2 lags+zero", new[] { Math.Log(0.08), Math.Log(0.3), 0.1, 0.0 }, Lags.TwoReal),
    new Model("2 lags+zero, no delay", new[] { Math.Log(0.08), Math.Log(0.3), 0.1 }, p => Lags.TwoReal(new[] { p[0], p[1], p[2], 0.0 })),
    new Model("2 lags in series", new[] { Math.Log(0.08), Math.Log(0.01), 0.0 }, Lags.Series),
    new Model("complex pair+zero", new[] { Math.Log(10.0), Math.Log(5.0), 0.0, 0.0 }, Lags.ComplexPair),
    new Model("3 lags", new[] { Math.Log(0.06), Math.Log(0.2), Math.Log(0.01), 0.1, 0.0, 0.0 }, Lags.ThreeReal),
};

var fitted = new List<(Model m, double[] p)>();
foreach (var m in models)
{
    var p = NelderMead.Minimise(x => Cost(train, m.Build(x)), m.Start, 3000);
    fitted.Add((m, p));
    var lags = m.Build(p);
    Console.WriteLine();
    Console.WriteLine($"== {m.Name}: {lags}");
    Console.WriteLine($"   rms um  train {Rms(train, lags) * 1e6:F1}   test {Rms(test, lags) * 1e6:F1}");
}

// Crossing times, measured and predicted, per run (mean over its movements).
Console.WriteLine();
double[] levels = { 0.01, 0.10, 0.50, 0.90, 0.99 };
Console.WriteLine("ms from command start at 1/10/50/90/99%, mean over a run's movements; bend3d mm");
foreach (var r in runs)
{
    Console.WriteLine($"{(IsTrain(r) ? "train" : "TEST ")} {r.Name}");
    Console.WriteLine($"   {"measured",-24} {Fmt(r.Crossings(null, levels))}");
    foreach (var (m, p) in fitted)
        Console.WriteLine($"   {m.Name,-24} {Fmt(r.Crossings(m.Build(p), levels))}");
}

static string Fmt((double[] t, double bend) c) =>
    string.Join(" ", c.t.Select(v => $"{v,6:F1}")) + $"   {c.bend,5:F2}";

static double Cost(List<Run> runs, Lags lags)
{
    if (lags == null) return 1e30;
    double sum = 0;
    foreach (var r in runs) sum += r.SquaredError(lags, out _);
    return sum;
}

static double Rms(List<Run> runs, Lags lags)
{
    double sum = 0; long count = 0;
    foreach (var r in runs) { sum += r.SquaredError(lags, out long c); count += c; }
    return Math.Sqrt(sum / count);
}


sealed class Model
{
    public Model(string name, double[] start, Func<double[], Lags> build) { Name = name; Start = start; Build = build; }
    public string Name { get; }
    public double[] Start { get; }
    public Func<double[], Lags> Build { get; }
}


/// <summary>
/// A sum of first-order lags with (possibly complex) time constants and weights
/// summing to one, plus a pure delay. Every rational transfer function with
/// distinct poles and unit DC gain is one of these.
/// </summary>
sealed class Lags
{
    public Complex[] Tau, Weight;
    public double DelayMs;
    public string Label;

    public static Lags OneLag(double[] p) => Make(new[] { (Complex)Math.Exp(p[0]) }, new Complex[] { 1 }, p[1],
        $"tau {Math.Exp(p[0]) * 1000:F1} ms, delay {p[1]:F2} ms");

    /// <summary>A share k of the input passed straight through, the rest lagged by tau: (1 + k tau s) / (1 + tau s).</summary>
    public static Lags LagWithDirect(double[] p)
    {
        double t = Math.Exp(p[0]), k = p[1];
        if (k < 0 || k > 0.5) return null;
        return Make(new Complex[] { t, 2e-4 }, new Complex[] { 1 - k, k }, 0.0,
            $"tau {t * 1000:F1} ms, direct share {k:F4} (zero {k * t * 1000:F1} ms)");
    }

    public static Lags TwoReal(double[] p)
    {
        double t1 = Math.Exp(p[0]), t2 = Math.Exp(p[1]), k = p[2];
        // (1-k)/(1+t1 s) + k/(1+t2 s) = (1 + tz s)/((1+t1 s)(1+t2 s)), tz = (1-k) t2 + k t1
        double tz = (1 - k) * t2 + k * t1;
        return Make(new Complex[] { t1, t2 }, new Complex[] { 1 - k, k }, p[3],
            $"tau1 {t1 * 1000:F1} ms, tau2 {t2 * 1000:F1} ms, weight2 {k:F3}, zero tz {tz * 1000:F1} ms, delay {p[3]:F2} ms");
    }

    public static Lags Series(double[] p)
    {
        double t1 = Math.Exp(p[0]), t2 = Math.Exp(p[1]);
        if (Math.Abs(t1 - t2) < 1e-6) t2 += 1e-6;
        double k = -t2 / (t1 - t2);
        return Make(new Complex[] { t1, t2 }, new Complex[] { 1 - k, k }, p[2],
            $"tau1 {t1 * 1000:F1} ms, tau2 {t2 * 1000:F1} ms in series, delay {p[2]:F2} ms");
    }

    public static Lags ComplexPair(double[] p)
    {
        double sigma = Math.Exp(p[0]), omega = Math.Exp(p[1]);
        var pole = new Complex(-sigma, omega);
        var tau = -1.0 / pole;
        var c = new Complex(0.5, p[2]);
        double wn = pole.Magnitude, zeta = sigma / wn;
        // zero of c/(1+tau s) + conj: numerator 2Re(c) + 2Re(c conj(tau)) s
        double tz = 2 * (c * System.Numerics.Complex.Conjugate(tau)).Real;
        return Make(new[] { tau, System.Numerics.Complex.Conjugate(tau) }, new[] { c, System.Numerics.Complex.Conjugate(c) }, p[3],
            $"wn {wn:F2} rad/s ({wn / 2 / Math.PI:F2} Hz), zeta {zeta:F3}, zero tz {tz * 1000:F1} ms, delay {p[3]:F2} ms");
    }

    public static Lags ThreeReal(double[] p)
    {
        double t1 = Math.Exp(p[0]), t2 = Math.Exp(p[1]), t3 = Math.Exp(p[2]);
        double k2 = p[3], k3 = p[4];
        return Make(new Complex[] { t1, t2, t3 }, new Complex[] { 1 - k2 - k3, k2, k3 }, p[5],
            $"tau {t1 * 1000:F1} / {t2 * 1000:F1} / {t3 * 1000:F1} ms, weights {1 - k2 - k3:F3} / {k2:F3} / {k3:F3}, delay {p[5]:F2} ms");
    }

    static Lags Make(Complex[] tau, Complex[] w, double delay, string label)
    {
        if (delay < -40 || delay > 60) return null;
        foreach (var t in tau) if (t.Real <= 1e-4 || t.Real > 5) return null;
        return new Lags { Tau = tau, Weight = w, DelayMs = delay, Label = label };
    }

    public override string ToString() => Label;

    /// <summary>
    /// Runs the model over u (1 ms samples), starting at rest at u[0]. Input taken
    /// as linear between samples, which each lag integrates exactly.
    /// </summary>
    public void Simulate(double[] u, int from, int to, double[] y)
    {
        int k = Tau.Length;
        var state = new Complex[k];
        var a = new Complex[k];
        const double dt = 0.001;
        for (int j = 0; j < k; j++) a[j] = Complex.Exp(-dt / Tau[j]);

        double Input(int n)
        {
            double x = n - DelayMs;
            int i = (int)Math.Floor(x);
            double f = x - i;
            if (i < from) return u[from];
            if (i + 1 > to) return u[to];
            return u[i] * (1 - f) + u[i + 1] * f;
        }

        double u0 = Input(from);
        for (int j = 0; j < k; j++) state[j] = u0;
        y[from] = u0;

        for (int n = from + 1; n <= to; n++)
        {
            double u1 = Input(n);
            double r = (u1 - u0) / dt;
            Complex sum = 0;
            for (int j = 0; j < k; j++)
            {
                var rt = r * Tau[j];
                state[j] = u1 - rt + (state[j] - u0 + rt) * a[j];
                sum += Weight[j] * state[j];
            }
            y[n] = sum.Real;
            u0 = u1;
        }
    }
}


sealed class Run
{
    public string Dir, Name;
    public double DurationS;
    public Pose6[] Sent, FilterOut, Feedback;
    public double[][] ULegs, YLegs;
    public static bool AxisMode = Environment.GetEnvironmentVariable("FIT_AXES") == "1";
    static double[][] Axes3(Pose6[] p) => new[] { p.Select(x => double.IsNaN(x.Roll) ? double.NaN : x.Surge).ToArray(), p.Select(x => double.IsNaN(x.Roll) ? double.NaN : x.Sway).ToArray(), p.Select(x => double.IsNaN(x.Roll) ? double.NaN : x.Heave).ToArray() };
    public List<(int Start, int End)> Moves = new();
    HexapodGeometry _geo;

    const int Before = 200, After = 900;

    public static Run Load(string dir, HexapodGeometry geo)
    {
        var r = new Run { Dir = dir, Name = Path.GetFileName(dir).Substring(11), _geo = geo };
        var token = r.Name.Split('-').First(s => s.EndsWith("s") && s.Contains('.'));
        r.DurationS = double.Parse(token.TrimEnd('s'), CultureInfo.InvariantCulture);

        var sentLines = File.ReadAllLines(Path.Combine(dir, "sent.csv")).Skip(1).ToArray();
        var recvLines = File.ReadAllLines(Path.Combine(dir, "received.csv")).Skip(1).ToArray();
        int n = Math.Min(sentLines.Length, recvLines.Length);

        r.Sent = new Pose6[n];
        r.Feedback = new Pose6[n];
        var commands = new string[n];
        var states = new string[n];
        for (int i = 0; i < n; i++)
        {
            var s = sentLines[i].Split(',');
            commands[i] = s[3];
            r.Sent[i] = new Pose6(D(s[8]), D(s[9]), D(s[10]), D(s[11]), D(s[12]), D(s[13]));
            var q = recvLines[i].Split(',');
            states[i] = q[4];
            r.Feedback[i] = q[12] == "" ? new Pose6(double.NaN, 0, 0, 0, 0, 0)
                : q.Length >= 18 ? new Pose6(D(q[15]), D(q[16]), D(q[17]), D(q[12]), D(q[13]), D(q[14]))
                : Pose6.Translation(D(q[12]), D(q[13]), D(q[14]));
        }

        int engage = Array.IndexOf(commands, "Engage");
        int disengage = Array.IndexOf(commands, "Disengage");
        if (disengage < 0) disengage = n - 1;

        // The filter, open-loop on what was sent, from the engage onwards.
        var model = Lab.Setup.Model;
        r.FilterOut = new Pose6[n];
        foreach (var axis in Axes.All)
        {
            var filter = new TrajectoryFilterModel(model.FilterAcceleration[axis], model.Frame);
            var input = new double[n - engage];
            for (int i = engage; i < n; i++) input[i - engage] = r.Sent[i][axis];
            var output = filter.Run(input);
            for (int i = 0; i < n; i++)
                r.FilterOut[i] = r.FilterOut[i].With(axis, i < engage ? r.Sent[i][axis] : output[i - engage]);
        }

        // Movements: stretches where the sent pose changes.
        int startOfMove = -1, lastChange = -1;
        for (int i = engage + 1; i < disengage; i++)
        {
            var d = r.Sent[i] - r.Sent[i - 1];
            bool changes = Math.Abs(d.Surge) + Math.Abs(d.Sway) + Math.Abs(d.Heave) > 1e-10;
            if (!changes) continue;
            if (startOfMove < 0 || i - lastChange > 20)
            {
                if (startOfMove >= 0) r.Moves.Add((startOfMove, lastChange));
                startOfMove = i;
            }
            lastChange = i;
        }
        if (startOfMove >= 0) r.Moves.Add((startOfMove, lastChange));

        r.ULegs = AxisMode ? Axes3(r.FilterOut) : Legs(r.FilterOut, geo);
        r.YLegs = AxisMode ? Axes3(r.Feedback) : Legs(r.Feedback, geo);
        return r;
    }

    static double[][] Legs(Pose6[] poses, HexapodGeometry geo)
    {
        var legs = new double[6][];
        for (int j = 0; j < 6; j++) legs[j] = new double[poses.Length];
        var tmp = new double[6];
        for (int i = 0; i < poses.Length; i++)
        {
            if (double.IsNaN(poses[i].Roll)) { for (int j = 0; j < 6; j++) legs[j][i] = double.NaN; continue; }
            geo.LegLengths(poses[i], tmp);
            for (int j = 0; j < 6; j++) legs[j][i] = tmp[j];
        }
        return legs;
    }

    (int from, int to) Window(int m)
    {
        int from = Moves[m].Start - Before;
        int to = Math.Min(Moves[m].End + After, m + 1 < Moves.Count ? Moves[m + 1].Start - 50 : Sent.Length - 1);
        return (from, to);
    }

    /// <summary>Rest offset between feedback and filter output, per leg, before the movement.</summary>
    double Offset(int leg, int from)
    {
        double s = 0; int c = 0;
        for (int i = from; i < from + 100; i++) { s += YLegs[leg][i] - ULegs[leg][i]; c++; }
        return s / c;
    }

    public double SquaredError(Lags lags, out long count)
    {
        double sum = 0; count = 0;
        var y = new double[Sent.Length];
        for (int m = 0; m < Moves.Count; m++)
        {
            var (from, to) = Window(m);
            for (int leg = 0; leg < ULegs.Length; leg++)
            {
                lags.Simulate(ULegs[leg], from, to, y);
                double off = Offset(leg, from);
                for (int i = from; i <= to; i++)
                {
                    double e = y[i] + off - YLegs[leg][i];
                    if (double.IsNaN(e)) continue;
                    sum += e * e; count++;
                }
            }
        }
        return sum;
    }

    /// <summary>Measured and predicted pose over one movement's window, both relative to their first sample.</summary>
    public (Pose6[] measured, Pose6[] predicted) Predict(Lags lags, int m)
    {
        var (from, to) = Window(m);
        var y = new double[6][];
        var offs = new double[6];
        for (int leg = 0; leg < 6; leg++)
        {
            y[leg] = new double[Sent.Length];
            lags.Simulate(ULegs[leg], from, to, y[leg]);
            offs[leg] = Offset(leg, from);
        }
        var measured = new Pose6[to - from + 1];
        var predicted = new Pose6[to - from + 1];
        var guess = Feedback[from];
        var lengths = new double[6];
        for (int i = from; i <= to; i++)
        {
            for (int leg = 0; leg < 6; leg++) lengths[leg] = y[leg][i] + offs[leg];
            guess = _geo.PoseFromLegLengths(lengths, guess);
            predicted[i - from] = guess;
            measured[i - from] = Feedback[i];
        }
        var p0 = predicted[0]; var m0 = measured[0];
        for (int i = 0; i < measured.Length; i++) { predicted[i] = predicted[i] - p0; measured[i] = measured[i] - m0; }
        return (measured, predicted);
    }

    /// <summary>As Predict, with the rotations' signs changed between the MBC's DOF and our geometry.</summary>
    public (Pose6[] measured, Pose6[] predicted) PredictFlipped(Lags lags, int m, Pose6 sign)
    {
        Pose6 F(Pose6 p) => new Pose6(p.Roll * sign.Roll, p.Pitch * sign.Pitch, p.Yaw * sign.Yaw, p.Surge, p.Sway, p.Heave);
        var (from, to) = Window(m);
        var u = new double[6][]; var y = new double[6][]; var offs = new double[6];
        var tmp = new double[6];
        for (int leg = 0; leg < 6; leg++) { u[leg] = new double[Sent.Length]; y[leg] = new double[Sent.Length]; }
        for (int i = from; i <= to; i++)
        {
            _geo.LegLengths(F(FilterOut[i]), tmp);
            for (int leg = 0; leg < 6; leg++) u[leg][i] = tmp[leg];
        }
        for (int i = from; i < from + 100; i++)
        {
            _geo.LegLengths(F(Feedback[i]), tmp);
            for (int leg = 0; leg < 6; leg++) offs[leg] += (tmp[leg] - u[leg][i]) / 100;
        }
        for (int leg = 0; leg < 6; leg++) lags.Simulate(u[leg], from, to, y[leg]);
        var measured = new Pose6[to - from + 1];
        var predicted = new Pose6[to - from + 1];
        var guess = F(Feedback[from]);
        var lengths = new double[6];
        for (int i = from; i <= to; i++)
        {
            for (int leg = 0; leg < 6; leg++) lengths[leg] = y[leg][i] + offs[leg];
            guess = _geo.PoseFromLegLengths(lengths, guess);
            predicted[i - from] = F(guess);
            measured[i - from] = Feedback[i];
        }
        var p0 = predicted[0]; var m0 = measured[0];
        for (int i = 0; i < measured.Length; i++) { predicted[i] = predicted[i] - p0; measured[i] = measured[i] - m0; }
        return (measured, predicted);
    }

    /// <summary>Mean crossing times over the movements, measured (lags null) or predicted.</summary>
    public (double[] t, double bend) Crossings(Lags lags, double[] levels)
    {
        var mean = new double[levels.Length];
        double bendMax = 0;
        var y = new double[6][];
        for (int j = 0; j < 6; j++) y[j] = new double[Sent.Length];

        for (int m = 0; m < Moves.Count; m++)
        {
            var (from, to) = Window(m);
            var poses = new Pose6[to - from + 1];
            if (lags == null)
            {
                for (int i = from; i <= to; i++) poses[i - from] = Feedback[i];
            }
            else
            {
                var offs = new double[ULegs.Length];
                for (int leg = 0; leg < ULegs.Length; leg++) { lags.Simulate(ULegs[leg], from, to, y[leg]); offs[leg] = Offset(leg, from); }
                var guess = Feedback[from];
                var lengths = new double[6];
                for (int i = from; i <= to; i++)
                {
                    for (int leg = 0; leg < ULegs.Length; leg++) lengths[leg] = y[leg][i] + offs[leg];
                    guess = AxisMode ? Pose6.Translation(lengths[0], lengths[1], lengths[2]) : _geo.PoseFromLegLengths(lengths, guess);
                    poses[i - from] = guess;
                }
            }

            var a = Sent[Moves[m].Start - 1];
            var b = Sent[Moves[m].End];
            double dx = b.Surge - a.Surge, dy = b.Sway - a.Sway, dz = b.Heave - a.Heave;
            double l2 = dx * dx + dy * dy + dz * dz;
            var o = poses[0];
            var progress = new double[poses.Length];
            for (int i = 0; i < poses.Length; i++)
            {
                double x = poses[i].Surge - o.Surge, yy = poses[i].Sway - o.Sway, z = poses[i].Heave - o.Heave;
                double along = (x * dx + yy * dy + z * dz) / l2;
                progress[i] = along;
                double ox = x - along * dx, oy = yy - along * dy, oz = z - along * dz;
                bendMax = Math.Max(bendMax, Math.Sqrt(ox * ox + oy * oy + oz * oz) * 1000);
            }
            for (int k = 0; k < levels.Length; k++)
            {
                for (int i = 1; i < progress.Length; i++)
                    if (progress[i - 1] < levels[k] && progress[i] >= levels[k])
                    {
                        double f = (levels[k] - progress[i - 1]) / (progress[i] - progress[i - 1]);
                        // ms from the first changed sample (the plan's T0)
                        mean[k] += (i - 1 + f + from - Moves[m].Start) / Moves.Count;
                        break;
                    }
            }
        }
        return (mean, bendMax);
    }

    static double D(string s) => double.Parse(s, CultureInfo.InvariantCulture);
}


static class NelderMead
{
    public static double[] Minimise(Func<double[], double> f, double[] start, int maxEvaluations)
    {
        int n = start.Length;
        var simplex = new double[n + 1][];
        var values = new double[n + 1];
        simplex[0] = (double[])start.Clone();
        for (int i = 0; i < n; i++)
        {
            simplex[i + 1] = (double[])start.Clone();
            simplex[i + 1][i] += Math.Abs(start[i]) > 0.5 ? 0.15 * Math.Abs(start[i]) : 0.2;
        }
        for (int i = 0; i <= n; i++) values[i] = f(simplex[i]);
        int evals = n + 1;

        while (evals < maxEvaluations)
        {
            var order = Enumerable.Range(0, n + 1).OrderBy(i => values[i]).ToArray();
            simplex = order.Select(i => simplex[i]).ToArray();
            values = order.Select(i => values[i]).ToArray();
            if (Math.Abs(values[n] - values[0]) <= 1e-10 * Math.Abs(values[0])) break;

            var centroid = new double[n];
            for (int i = 0; i < n; i++) for (int j = 0; j < n; j++) centroid[j] += simplex[i][j] / n;

            double[] Along(double t) => centroid.Select((c, j) => c + t * (simplex[n][j] - c)).ToArray();

            var reflected = Along(-1); double fr = f(reflected); evals++;
            if (fr < values[0])
            {
                var expanded = Along(-2); double fe = f(expanded); evals++;
                if (fe < fr) { simplex[n] = expanded; values[n] = fe; } else { simplex[n] = reflected; values[n] = fr; }
            }
            else if (fr < values[n - 1]) { simplex[n] = reflected; values[n] = fr; }
            else
            {
                var contracted = fr < values[n] ? Along(-0.5) : Along(0.5);
                double fc = f(contracted); evals++;
                if (fc < Math.Min(fr, values[n])) { simplex[n] = contracted; values[n] = fc; }
                else
                {
                    for (int i = 1; i <= n; i++)
                    {
                        simplex[i] = simplex[i].Select((v, j) => simplex[0][j] + 0.5 * (v - simplex[0][j])).ToArray();
                        values[i] = f(simplex[i]); evals++;
                    }
                }
            }
        }
        int best = Array.IndexOf(values, values.Min());
        return simplex[best];
    }
}
