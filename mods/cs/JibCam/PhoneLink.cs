using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Jibbers.Sdk;

namespace JibCam;

/// <summary>
/// The phone's sticks and modes as last sent. Looking arrives separately as summed turns
/// (<see cref="PhoneLink.TakeLook"/>), so no drag is lost or doubled however the requests arrive.
/// </summary>
/// <param name="MoveX">Stick, -1..1, right.</param>
/// <param name="MoveY">Stick, -1..1, forward.</param>
/// <param name="Lift">-1, 0 or 1: down, still, up.</param>
/// <param name="Zoom">0.5..8.</param>
/// <param name="Speed">Move speed multiplier (the phone's speed button).</param>
/// <param name="Gyro">The phone's own turn (Unity axes, before recentering), when gyro mode is on.</param>
internal readonly record struct PhoneInput(float MoveX, float MoveY, float Lift, float Zoom, float Speed, (Vector3 Forward, Vector3 Up)? Gyro);

/// <summary>
/// The meeting point of the web server's threads and the game's main thread: the phone's input
/// and presses go in, the latest JPEG of the picture and a status line come out. Thread-safe.
/// </summary>
internal sealed class PhoneLink
{
    readonly object gate = new();
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly ConcurrentQueue<string> commands = new();
    PhoneInput input;
    bool hasInput;
    long inputSeq;
    float lookYaw, lookPitch;
    long lastSeenMs = long.MinValue / 2;
    byte[]? jpeg;
    long frameSeq, frameMs;
    volatile string status = "{\"replay\":false}";

    /// <summary>The phone talked to us in the last 3 seconds.</summary>
    public bool Connected => clock.ElapsedMilliseconds - Volatile.Read(ref lastSeenMs) < 3000;

    /// <summary>The last address that sent input (for the log).</summary>
    public string? Peer { get; private set; }

    // ---- from the phone (server threads) ----

    /// <summary>
    /// Parses "yaw,pitch,moveX,moveY,lift,zoom,speed,gyro[,fx,fy,fz,ux,uy,uz[,ms]]": the degrees
    /// dragged since the last post, the stick, and with gyro=1 where the phone points (and when the
    /// phone measured it, on its own clock). False for anything else.
    /// </summary>
    /// <param name="seq">The post's number (counting up), when the phone sends one: several are in flight at once, so an older one arriving late adds its drags but doesn't undo a newer aim.</param>
    public bool TakeInput(string body, string peer, long seq = 0)
    {
        var parts = body.Trim().Split(',');
        if (parts.Length is not (8 or 14 or 15)) return false;
        var v = new float[parts.Length];
        for (var i = 0; i < parts.Length; i++)
            if (!float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out v[i]) || !float.IsFinite(v[i])) return false;
        (Vector3, Vector3)? gyro = null;
        if (v[7] != 0)
        {
            if (parts.Length < 14) return false;
            Vector3 f = new(v[8], v[9], v[10]), u = new(v[11], v[12], v[13]);
            if (CamMath.Length(f) < 0.5f || CamMath.Length(u) < 0.5f) return false;
            gyro = (f, u);
        }
        var p = new PhoneInput(Math.Clamp(v[2], -1, 1), Math.Clamp(v[3], -1, 1), Math.Clamp(v[4], -1, 1),
            Math.Clamp(v[5], 0.5f, 8), Math.Clamp(v[6], 0.1f, 8), gyro);
        lock (gate)
        {
            if (seq == 0 || seq > inputSeq || seq < inputSeq - 100_000)
            {
                input = p;
                inputSeq = seq;
            }
            if (gyro is { } g && parts.Length == 15) AddSample(v[14], g.Item1, g.Item2);
            hasInput = true;
            // A burst of drags between two frames adds up; anything absurd is a bad client.
            lookYaw = Math.Clamp(lookYaw + Math.Clamp(v[0], -360, 360), -720, 720);
            lookPitch = Math.Clamp(lookPitch + Math.Clamp(v[1], -180, 180), -360, 360);
            Peer = peer;
        }
        Touch();
        return true;
    }

    // ---- the phone's aim, on the phone's own clock ----
    // Each sample says when the phone measured it, so the aim can be replayed evenly a moment behind,
    // however unevenly Wi-Fi delivers the samples.

    /// <summary>How far behind (ms) the aim is replayed: covers Wi-Fi's usual unevenness.</summary>
    public const int AimDelayMs = 35;
    readonly (double Ms, Vector3 F, Vector3 U)[] samples = new (double, Vector3, Vector3)[64];
    int sampleCount, sampleHead;
    double phoneToLink = double.NaN; // link ms minus phone ms for the quickest sample seen (creeping up, for clock drift)
    long lastSampleAt; // link ms

    void AddSample(double phoneMs, Vector3 f, Vector3 u)
    {
        if (sampleCount > 0)
        {
            var newest = samples[(sampleHead + sampleCount - 1) % samples.Length].Ms;
            if (phoneMs <= newest)
            {
                // Older: already past it; unless it would be a second late, which no post is: the page
                // started again (its clock with it): start over.
                if (clock.ElapsedMilliseconds - (phoneMs + phoneToLink) < 1000) return;
                sampleCount = sampleHead = 0;
                phoneToLink = double.NaN;
            }
        }
        lastSampleAt = clock.ElapsedMilliseconds;
        var gap = clock.ElapsedMilliseconds - phoneMs;
        phoneToLink = double.IsNaN(phoneToLink) || gap < phoneToLink ? gap : phoneToLink + 0.02;
        if (sampleCount == samples.Length) { sampleHead = (sampleHead + 1) % samples.Length; sampleCount--; }
        samples[(sampleHead + sampleCount) % samples.Length] = (phoneMs, f, u);
        sampleCount++;
    }

    /// <summary>Where the phone pointed <see cref="AimDelayMs"/> ago, between the two samples around then; null without timed samples (or none lately: then the latest aim is used as it comes).</summary>
    public (Vector3 Forward, Vector3 Up)? AimNow()
    {
        lock (gate)
        {
            if (sampleCount == 0 || double.IsNaN(phoneToLink) || clock.ElapsedMilliseconds - lastSampleAt > 500) return null;
            var t = clock.ElapsedMilliseconds - AimDelayMs - phoneToLink; // on the phone's clock
            var newest = samples[(sampleHead + sampleCount - 1) % samples.Length];
            if (t >= newest.Ms) return (newest.F, newest.U);
            for (var i = sampleCount - 2; i >= 0; i--)
            {
                var a = samples[(sampleHead + i) % samples.Length];
                var b = samples[(sampleHead + i + 1) % samples.Length];
                if (t < a.Ms) continue;
                var k = (float)((t - a.Ms) / Math.Max(1e-3, b.Ms - a.Ms));
                return (CamMath.Normalize(a.F + (b.F - a.F) * k, b.F), CamMath.Normalize(a.U + (b.U - a.U) * k, b.U));
            }
            var oldest = samples[sampleHead];
            return (oldest.F, oldest.U);
        }
    }

    public void Touch() => Volatile.Write(ref lastSeenMs, clock.ElapsedMilliseconds);

    static readonly HashSet<string> Known = new() { "record", "recenter", "snap", "follow", "lock", "rider", "vertical", "portrait", "landscape" };

    /// <summary>"teleport:x,y": a point on the picture (0..1 from its top left).</summary>
    public static bool TryTeleport(string command, out float x, out float y)
    {
        x = y = 0;
        if (!command.StartsWith("teleport:", StringComparison.Ordinal)) return false;
        var parts = command[9..].Split(',');
        return parts.Length == 2
            && float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out x)
            && float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out y)
            && x is >= 0 and <= 1 && y is >= 0 and <= 1;
    }

    public bool Command(string name)
    {
        if (!Known.Contains(name) && !TryTeleport(name, out _, out _)) return false;
        if (commands.Count < 32) commands.Enqueue(name);
        Touch();
        return true;
    }

    /// <summary>Waits up to <paramref name="waitMs"/> for a picture newer than <paramref name="after"/>.</summary>
    public (byte[]? Jpeg, long Seq) WaitFrame(long after, int waitMs)
    {
        var (j, seq, _) = WaitTimedFrame(after, waitMs);
        return (j, seq);
    }

    /// <summary>As <see cref="WaitFrame"/>, with when the picture was taken (ms on this link's clock).</summary>
    public (byte[]? Jpeg, long Seq, long Ms) WaitTimedFrame(long after, int waitMs)
    {
        Touch();
        var end = clock.ElapsedMilliseconds + waitMs;
        lock (gate)
        {
            while (frameSeq <= after || jpeg is null)
            {
                var left = end - clock.ElapsedMilliseconds;
                if (left <= 0 || !Monitor.Wait(gate, (int)left)) break;
            }
            return frameSeq > after ? (jpeg, frameSeq, frameMs) : (null, frameSeq, frameMs);
        }
    }

    /// <summary>Milliseconds on this link's clock (frame times are on it).</summary>
    public long NowMs => clock.ElapsedMilliseconds;

    public string Status => status;

    // ---- from the game (main thread) ----

    public PhoneInput? Input()
    {
        lock (gate) return hasInput ? input : null;
    }

    /// <summary>The degrees dragged since the last call (yaw right, pitch up).</summary>
    public (float Yaw, float Pitch) TakeLook()
    {
        lock (gate)
        {
            var r = (lookYaw, lookPitch);
            lookYaw = lookPitch = 0;
            return r;
        }
    }

    public bool NextCommand(out string name) => commands.TryDequeue(out name!);

    public void DropCommands() { while (commands.TryDequeue(out _)) { } }

    public void PublishFrame(byte[] picture, long? takenMs = null)
    {
        lock (gate)
        {
            jpeg = picture;
            frameMs = takenMs ?? clock.ElapsedMilliseconds;
            frameSeq++;
            Monitor.PulseAll(gate);
        }
    }

    public void SetStatus(string json) => status = json;
}
