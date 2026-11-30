using System.Globalization;
using System.Numerics;
using RiderPov;

/// <summary>
/// Replays rider measurements recorded in the real game (Rider POV's flight recorder) through the
/// director. real_dub9.csv holds 15 s of riding including a dub cork 900 and another big spin, the jump
/// where a 900 felt like a 2100 because the view turned half as much again as the body.
/// </summary>
static class RealRideTests
{
    sealed record Row(float T, float Dt, RiderFrame Frame, float GroundY);

    static List<Row> Load()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "real_dub9.csv");
        var lines = File.ReadAllLines(path);
        var header = lines[0].Split(',');
        int I(string name) => Array.IndexOf(header, name);
        var rows = new List<Row>();
        foreach (var line in lines.Skip(1))
        {
            var c = line.Split(',');
            float F(string name) => float.Parse(c[I(name)], CultureInfo.InvariantCulture);
            Vector3 V(string prefix) => new(F(prefix + "X"), F(prefix + "Y"), F(prefix + "Z"));
            Vector3 W(string a, string b, string d) => new(F(a), F(b), F(d));
            var under = F("underDist");
            WorldHit? hit = float.IsNaN(under) ? null : new WorldHit(under, V("hips") - Vector3.UnitY * (under + Terrain.HipHeight), Vector3.UnitY, (int)F("underId"), F("underTerrain") > 0);
            var frame = new RiderFrame(F("dt"), V("head"), new Quaternion(F("headQx"), F("headQy"), F("headQz"), F("headQw")),
                W("chestFx", "chestFy", "chestFz"), W("chestUx", "chestUy", "chestUz"), V("hips"), F("clearance"), hit,
                W("pelvisFx", "pelvisFy", "pelvisFz"), F("headHeight"));
            rows.Add(new Row(F("t"), F("dt"), frame, F("hipsY") - Terrain.HipHeight - F("clearance")));
        }
        return rows;
    }

    /// <summary>The slope the rider was on, rebuilt from where the recorder saw the snow under them.</summary>
    static TestWorld Slope(List<Row> rows)
    {
        var samples = rows.Where(r => r.Frame.Clearance < 0.3f).Select(r => (r.Frame.Hips.X, r.Frame.Hips.Z, r.GroundY)).ToArray();
        return new TestWorld((x, z) =>
        {
            var best = samples.MinBy(s => (s.X - x) * (s.X - x) + (s.Z - z) * (s.Z - z));
            return best.GroundY;
        });
    }

    static float Turned(Quaternion a, Quaternion b) => 2 * MathF.Acos(Math.Clamp(MathF.Abs(Quaternion.Dot(a, b)), 0, 1)) * 180 / MathF.PI;

    [Test]
    static void TheViewTurnsAsMuchAsTheBodyInRealSpins()
    {
        // Each trick is measured from half a second before takeoff to half a second after landing: in the
        // game spins often start on the snow, and the view may finish a turn just after the body did.
        var rows = Load();
        var world = Slope(rows);
        var director = new GazeDirector();
        var options = new PovOptions();
        var history = new List<(float T, bool Air, Vector3 Body, Vector3 View, float BodyPath, float ViewPath)>();
        Quaternion? lastBody = null, lastView = null;
        foreach (var row in rows)
        {
            var shot = director.Update(row.Frame, world, options);
            var chest = PovMath.LookRotation(row.Frame.ChestForward, row.Frame.ChestUp);
            var bodySpin = lastBody is { } b ? PovMath.AngularVelocity(b, chest, 1) : Vector3.Zero;
            var viewSpin = lastView is { } v ? PovMath.AngularVelocity(v, shot.Rotation, 1) : Vector3.Zero;
            history.Add((row.T, director.Airborne, bodySpin, viewSpin, lastBody is { } b2 ? Turned(b2, chest) : 0, lastView is { } v2 ? Turned(v2, shot.Rotation) : 0));
            lastBody = chest;
            lastView = shot.Rotation;
        }
        var report = new List<string>();
        var checkedSpins = 0;
        for (var i = 1; i < history.Count; i++)
        {
            if (!history[i].Air || history[i - 1].Air)
                continue;
            var end = i;
            while (end < history.Count - 1 && history[end].Air) end++;
            var from = history[i].T - 0.5f;
            var to = history[end].T + 0.5f;
            var window = history.Where(h => h.T >= from && h.T <= to).ToList();
            var axis = Vector3.Normalize(window.Aggregate(Vector3.Zero, (a, h) => a + h.Body) + new Vector3(0, 1e-6f, 0));
            var netBody = window.Sum(h => Vector3.Dot(h.Body, axis)) * 180 / MathF.PI;
            var netView = window.Sum(h => Vector3.Dot(h.View, axis)) * 180 / MathF.PI;
            var bodyPath = window.Sum(h => h.BodyPath);
            var viewPath = window.Sum(h => h.ViewPath);
            report.Add($"t={history[i].T:0.0}: body {netBody:0} net ({bodyPath:0} path), view {netView:0} net ({viewPath:0} path)");
            if (netBody > 120)
                Assert.True(netView < netBody * 1.12f + 30, $"at t={history[i].T:0.0} a {netBody:0} degree turn turned the view {netView:0}");
            if (netBody > 300)
            {
                checkedSpins++;
                // Turning further than the body is what makes a trick feel bigger than it was; a little less
                // (the eyes staying on the line or the landing) is fine.
                Assert.True(netView < netBody * 1.12f && netView > netBody * 0.75f, $"at t={history[i].T:0.0} the body turned {netBody:0} degrees and the view {netView:0}");
                Assert.True(viewPath < bodyPath * 1.2f, $"at t={history[i].T:0.0} the view's path was {viewPath:0} degrees against the body's {bodyPath:0}");
            }
            i = end;
        }
        Console.WriteLine("  real spins: " + string.Join("; ", report));
        Assert.True(checkedSpins >= 2, $"only {checkedSpins} big spins were seen in the recording");
    }

    [Test]
    static void NoJoltsOnTheRealRide()
    {
        var rows = Load();
        var world = Slope(rows);
        var director = new GazeDirector();
        var options = new PovOptions();
        Quaternion? last = null;
        Vector3? lastSpin = null;
        var worst = 0f;
        var worstT = 0f;
        Vector3? lastHips = null;
        var sinceTeleport = 1f;
        foreach (var row in rows)
        {
            var shot = director.Update(row.Frame, world, options);
            // A respawn moves the rider tens of metres in one frame: the view cuts with it, as it should.
            sinceTeleport = lastHips is { } h && (row.Frame.Hips - h).Length() > 8 ? 0 : sinceTeleport + row.Dt;
            lastHips = row.Frame.Hips;
            if (sinceTeleport < 0.5f)
            {
                last = shot.Rotation;
                lastSpin = null;
                continue;
            }
            if (last is { } l && row.Dt > 1e-4f)
            {
                var spin = PovMath.AngularVelocity(l, shot.Rotation, row.Dt);
                if (lastSpin is { } ls && row.T > rows[0].T + 0.5f)
                {
                    var change = (spin - ls).Length() * 180 / MathF.PI / row.Dt;
                    if (change > worst) (worst, worstT) = (change, row.T);
                }
                lastSpin = spin;
            }
            last = shot.Rotation;
        }
        Assert.True(worst < 9000, $"the view's turning changed at {worst:0} deg/s² at t={worstT:0.00}");
    }
}
