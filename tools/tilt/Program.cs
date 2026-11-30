using System.Globalization;
// Rotation of the platform (MBC DOF feedback) during each movement, relative to the rest
// before it: value when the platform has covered 50% of the way, and the largest |value|.
var ci = CultureInfo.InvariantCulture;
foreach (var run in Directory.GetDirectories(args[0]).Where(d => string.Compare(Path.GetFileName(d), "2026-11-25_17-57") > 0 && Path.GetFileName(d).Contains("move")).OrderBy(d => d))
{
    var r = File.ReadLines(Path.Combine(run, "received.csv")).Skip(1).Select(l => l.Split(','))
        .Where(f => f.Length > 17 && f[12] != "" && f[4] == "Engaged")
        .Select(f => (t: double.Parse(f[2], ci), x: double.Parse(f[12], ci), y: double.Parse(f[13], ci), roll: double.Parse(f[15], ci), pitch: double.Parse(f[16], ci), yaw: double.Parse(f[17], ci))).ToList();
    double D(int i) => Math.Sqrt(r[i].x * r[i].x + r[i].y * r[i].y);
    Console.WriteLine(Path.GetFileName(run).Substring(11, 8) + " " + Path.GetFileName(run).Substring(37));
    // movements: find stretches where distance from neutral changes by more than 1 mm from the previous rest
    int i0 = 0;
    while (i0 < r.Count - 1)
    {
        double rest = D(i0);
        int s = i0; while (s < r.Count && Math.Abs(D(s) - rest) < 0.0005) s++;
        if (s >= r.Count) break;
        int restIndex = Math.Max(i0, s - 50);
        double goal = rest < 0.06 ? 0.13 : 0.0;
        int e = s; while (e < r.Count && Math.Abs(D(e) - goal) > 0.0005) e++;
        if (e >= r.Count) break;
        int half = s; while (half < e && Math.Abs(D(half) - rest) < 0.065) half++;
        var b = r[restIndex];
        string V(Func<(double t,double x,double y,double roll,double pitch,double yaw), double> f)
        {
            double mid = (f(r[half]) - f(b)) * 1000;
            double peak = Enumerable.Range(s, e - s).Select(k => (f(r[k]) - f(b)) * 1000).OrderBy(v => -Math.Abs(v)).First();
            return $"{mid,6:F3}/{peak,6:F3}";
        }
        Console.WriteLine($"   {(goal > 0 ? "out " : "back")}  roll {V(p => p.roll)}  pitch {V(p => p.pitch)}  yaw {V(p => p.yaw)}   (mrad at 50% / largest)");
        i0 = e + 50;
    }
}
