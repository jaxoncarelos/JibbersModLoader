using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Jibbers.Sdk;
using Jibbers.Sdk.Game.Event;
using Jibbers.Sdk.Interop;
using Jibbers.Sdk.Symbols;
using JibCam.Integration;
using JibCam.Server;
using Follow = Jibbers.Sdk.Game.Camera.Follow;

namespace JibCam;

/// <summary>
/// Jib Cam: film your replays with your phone. The mod serves a web page on your network; scan
/// the code shown in a replay and the phone becomes the camera: point it to aim (its gyro), see the
/// shot full screen, walk with a thumb stick, drag to nudge the aim, pinch to zoom, or lock the
/// camera on the rider. Clips are saved as MP4 in Videos\Jibbers Clips.
/// </summary>
public sealed class JibCamMod : JibbersMod
{
    const int Port = 47830;

    public override string Id => "jib_cam";
    public override string Name => "Jib Cam";
    public override string Author => "chrisrca";
    public override string Description => "Film replays with your phone: scan the code in a replay, point the phone to aim, record MP4 clips. No app needed.";

    [Choice("Clip quality", "1080p", "720p", "1080p", "1440p")] public string Quality { get; private set; } = "1080p";
    [Choice("Phone picture", "Medium", "Low", "Medium", "High",
        Tooltip = "The picture sent to the phone. Lower is smoother on a slow network; clips record at the clip quality either way.")]
    public string Preview { get; private set; } = "Medium";

    readonly PhoneLink link = new();
    readonly Stopwatch clock = Stopwatch.StartNew();
    WebServer? server;
    VirtualCam? cam;
    GameOverlay? overlay;
    volatile bool inReplay;
    volatile string url = "", qrText = "";
    bool wasConnected, overlayBroken;
    int lastFrame = -1;
    double nextStatusAt;
    string lastProblem = "";

    public override void OnLoad()
    {
        cam = new VirtualCam(Log);
        overlay = new GameOverlay(Log);
        StartServers();
        Follow.LateUpdateMethod.Before((self, _) => Frame(self));
        EnterReplay.Subscribe(_ => { inReplay = true; cam?.EnterReplay(); });
        ExitReplay.Subscribe(_ => { inReplay = false; cam?.Leave(); });
        ChangeScene.Subscribe(_ => { inReplay = false; cam?.Leave(); });
    }

    void StartServers()
    {
        var addresses = Certificate.LocalAddresses();
        var code = Certificate.AccessCode();
        var host = addresses.Count > 0 ? addresses[0].ToString() : "<this PC's IP address>";
        try
        {
            // HTTPS: phones only let a secure page read the gyro.
            server = new WebServer(Port, Certificate.For(addresses, Log), code, link, () => cam?.Recorder.LastSavedPath, Log);
            server.Start();
            url = $"https://{host}:{Port}/?k={code}";
            // In the QR code: the same link in capitals only (the code's compact alphanumeric mode:
            // a much smaller code); the server sends /CODE on to /?k=code.
            qrText = $"HTTPS://{host}:{Port}/{code.ToUpperInvariant()}";
            Log($"Jib Cam: scan the code in a replay, or open {url} on your phone (same network).");
            foreach (var other in addresses.Skip(1)) Log($"  (or https://{other}:{Port}/?k={code} if that one doesn't load)");
            Log("  The first time, the phone warns about the game's own certificate: choose Advanced > Continue. Windows may ask to let Jibbers through the firewall: allow it on private networks.");
        }
        catch (SocketException e)
        {
            Log($"Jib Cam couldn't listen on port {Port}: {e.Message}. Is another copy of the game running?");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or InvalidOperationException)
        {
            Log($"Jib Cam couldn't start its web server: {e.Message}");
        }
    }

    public override void OnSettingChanged(string key, JsonNode value)
    {
        if (key == "enabled" && !Enabled) MainThread.Later(() => { cam?.Hold(); overlay?.Hide(); });
    }

    public override JsonNode? OnCommand(string cmd, JsonObject request) => cmd switch
    {
        "jib_cam.url" => new JsonObject { ["url"] = url, ["connected"] = link.Connected, ["peer"] = link.Peer },
        _ => null,
    };

    public override void OnUnload()
    {
        server?.Dispose();
        server = null;
        var c = cam;
        var o = overlay;
        cam = null;
        overlay = null;
        MainThread.Run(() => { c?.Dispose(); o?.Dispose(); });
    }

    bool? hadMotion;

    void Frame(nint follow)
    {
        if (cam is null) return;
        // Once a frame, however many follow cameras there are.
        var frame = Il2Cpp.Unbox<int>(Unity.CallStatic(Unity.Class("UnityEngine.Time"), "get_frameCount"));
        if (frame == lastFrame) return;
        lastFrame = frame;

        var connected = link.Connected;
        if (connected != wasConnected)
        {
            wasConnected = connected;
            Log(connected ? $"phone connected ({link.Peer})" : "phone disconnected");
            if (!connected) { link.DropCommands(); hadMotion = null; }
        }
        // Whether the phone's motion sensors aim the camera (for the log: an iPhone needs a tap to allow them).
        if (connected && link.Input() is { } input && (input.Gyro is not null) != hadMotion)
        {
            hadMotion = input.Gyro is not null;
            Log(hadMotion == true ? "phone motion: on (the phone aims)" : "phone motion: off (only drags aim; an iPhone asks to allow motion on a tap)");
        }

        if (inReplay && connected)
        {
            try
            {
                cam.Frame(follow, Quality, Preview, link);
                lastProblem = "";
            }
            catch (Exception e) when (e is InvalidOperationException or Il2CppException or MissingMethodException or MissingMemberException or SymbolException)
            {
                var problem = e.Message;
                if (problem != lastProblem) Log($"camera: {lastProblem = problem}");
            }
        }
        else
        {
            cam.Hold();
            link.DropCommands();
        }

        ShowOverlay(connected);

        var now = clock.Elapsed.TotalSeconds;
        if (now >= nextStatusAt)
        {
            nextStatusAt = now + 0.1;
            link.SetStatus(Status());
        }
    }

    void ShowOverlay(bool connected)
    {
        if (overlay is null || overlayBroken) return;
        try
        {
            if (!inReplay || url.Length == 0) { overlay.Hide(); return; }
            var c = cam!;
            var tag = c.RecordingSince is { } since
                ? $"REC {(int)(DateTime.UtcNow - since).TotalMinutes}:{(DateTime.UtcNow - since).Seconds:00}"
                : "Jib Cam";
            overlay.Show(new OverlayState(qrText, tag));
        }
        catch (Exception e) when (e is InvalidOperationException or Il2CppException or MissingMethodException or MissingMemberException or SymbolException or ArgumentException)
        {
            overlayBroken = true;
            Log($"couldn't draw Jib Cam's corner: {e.Message}. The link is in this log.");
            overlay.Dispose();
        }
    }

    string Status()
    {
        var c = cam!;
        var rec = c.RecordingSince is { } since ? (int)(DateTime.UtcNow - since).TotalSeconds : -1;
        return new JsonObject
        {
            ["replay"] = inReplay,
            ["live"] = c.Active,
            ["rec"] = rec,
            ["follow"] = c.Following,
            ["vertical"] = c.Vertical,
            ["saved"] = c.JustSaved,
            ["clip"] = c.Recorder.LastSavedPath is not null,
            ["msg"] = c.Message,
            ["quality"] = Quality,
            ["away"] = inReplay && !GameFocused(),
        }.ToJsonString();
    }

    /// <summary>Whether the game's window is in front (tabbed out, the game is quiet, so a clip would be too).</summary>
    static bool GameFocused()
    {
        try { return Il2Cpp.Unbox<bool>(Unity.CallStatic(Unity.Class("UnityEngine.Application"), "get_isFocused")); }
        catch (Exception e) when (e is Il2CppException or InvalidOperationException or MissingMethodException) { return true; }
    }
}
