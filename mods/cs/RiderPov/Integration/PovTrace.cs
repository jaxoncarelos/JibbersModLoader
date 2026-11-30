using System.Globalization;
using Vector3 = System.Numerics.Vector3;
using System.Text;
using Jibbers.Sdk;

namespace RiderPov;

/// <summary>
/// A flight recorder for tuning: every frame, what was measured on the rider and what the view did. The
/// last two minutes are kept and written to JibbersMods/diagnostics/rider_pov_trace.csv in the
/// background every 15 seconds and whenever the POV stops.
/// </summary>
internal sealed class PovTrace
{
    const int Capacity = 60 * 120;
    const string Header = "t,dt,hipsX,hipsY,hipsZ,headX,headY,headZ,headQx,headQy,headQz,headQw,chestFx,chestFy,chestFz,chestUx,chestUy,chestUz,pelvisFx,pelvisFy,pelvisFz,clearance,headHeight,underDist,underTerrain,underId,selfHits,"
        + "airborne,phase,switch,air,switchW,spin,opening,headYaw,headPitch,eyeYaw,eyePitch,omegaX,omegaY,omegaZ,crashing,active,spotting,targetX,targetY,targetZ,camX,camY,camZ,camFx,camFy,camFz,camUx,camUy,camUz,speed";
    readonly string[] lines = new string[Capacity];
    readonly string path;
    int next, count;
    float clock, sinceFlush;
    Task? writing;

    public PovTrace()
    {
        var folder = Path.Combine(Bootstrap.ModsDir, "diagnostics");
        Directory.CreateDirectory(folder);
        path = Path.Combine(folder, "rider_pov_trace.csv");
    }

    public void Add(in RiderFrame f, in PovShot shot, GazeDirector director, int selfHits)
    {
        clock += f.DeltaTime;
        var d = director.Debug;
        var forward = Vector3.Transform(Vector3.UnitZ, shot.Rotation);
        var up = Vector3.Transform(Vector3.UnitY, shot.Rotation);
        var target = shot.Target ?? new Vector3(float.NaN);
        var b = new StringBuilder(512);
        void N(float v) => b.Append(v.ToString("0.####", CultureInfo.InvariantCulture)).Append(',');
        void V(Vector3 v) { N(v.X); N(v.Y); N(v.Z); }
        N(clock); N(f.DeltaTime); V(f.Hips); V(f.Head);
        N(f.HeadRotation.X); N(f.HeadRotation.Y); N(f.HeadRotation.Z); N(f.HeadRotation.W);
        V(f.ChestForward); V(f.ChestUp); V(f.PelvisForward);
        N(f.Clearance); N(f.HeadHeight);
        N(f.UnderFeet?.Distance ?? float.NaN); b.Append(f.UnderFeet is { Terrain: true } ? 1 : 0).Append(','); b.Append(f.UnderFeet?.SurfaceId ?? 0).Append(',');
        b.Append(selfHits).Append(',');
        b.Append(director.Airborne ? 1 : 0).Append(',').Append(director.Phase).Append(',').Append(director.Switch ? 1 : 0).Append(',');
        N(d.Air); N(d.Switch); N(d.Spin); N(d.Opening); N(d.Head.X); N(d.Head.Y); N(d.Eyes.X); N(d.Eyes.Y); V(d.AngularVelocity);
        b.Append(d.Crashing ? 1 : 0).Append(',').Append(shot.Active ? 1 : 0).Append(',').Append(shot.Spotting ? 1 : 0).Append(',');
        V(target); V(shot.Position); V(forward); V(up); N(director.Velocity.Length());
        b.Length--;
        lines[next] = b.ToString();
        next = (next + 1) % Capacity;
        count = Math.Min(count + 1, Capacity);
        if ((sinceFlush += f.DeltaTime) > 15)
            Flush();
    }

    public void Flush()
    {
        sinceFlush = 0;
        if (count == 0 || writing is { IsCompleted: false })
            return;
        var snapshot = new string[count];
        for (var i = 0; i < count; i++)
            snapshot[i] = lines[(next - count + i + Capacity) % Capacity];
        writing = Task.Run(() =>
        {
            try
            {
                File.WriteAllLines(path, new[] { Header }.Concat(snapshot));
            }
            catch
            {
            }
        });
    }
}
