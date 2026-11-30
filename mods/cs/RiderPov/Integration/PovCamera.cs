using Jibbers.Sdk;
using Jibbers.Sdk.Interop;

namespace RiderPov;

/// <summary>
/// Writes the POV onto the game's follow camera after the game has moved it, and gives everything
/// back (lens, near plane, the rider's head) the moment the POV stops.
/// </summary>
internal sealed unsafe class PovCamera : IDisposable
{
    readonly Action<string> log;
    GameRef? camera, transform;
    nint follow;
    (float FieldOfView, float NearClip)? original;
    readonly List<(GameRef Renderer, bool WasEnabled)> hidden = new();
    nint hiddenHead;

    public PovCamera(Action<string> log) => this.log = log;

    public bool Attach(nint followCamera)
    {
        if (followCamera == follow && camera is not null && !Unity.IsNull(camera.Target))
            return true;
        Release();
        camera?.Dispose();
        transform?.Dispose();
        camera = transform = null;
        follow = followCamera;
        var component = Unity.GetComponent(followCamera, Unity.Class("UnityEngine.Camera"));
        if (component == 0 || Unity.IsNull(component))
            return false;
        camera = new GameRef(component);
        transform = new GameRef(Unity.Transform(followCamera));
        return true;
    }

    public void Apply(in PovShot shot, nint headBone, bool hideHead)
    {
        if (camera is null || transform is null || Unity.IsNull(camera.Target) || Unity.IsNull(transform.Target))
            return;
        original ??= (Unity.Call<float>(camera.Target, "get_fieldOfView"), Unity.Call<float>(camera.Target, "get_nearClipPlane"));
        var position = new Vector3(shot.Position.X, shot.Position.Y, shot.Position.Z);
        var rotation = new Quaternion(shot.Rotation.X, shot.Rotation.Y, shot.Rotation.Z, shot.Rotation.W);
        Unity.Call(transform.Target, "SetPositionAndRotation", (nint)(&position), (nint)(&rotation));
        UnityProperties.Set(camera.Target, "set_fieldOfView", shot.FieldOfView);
        UnityProperties.Set(camera.Target, "set_nearClipPlane", 0.05f);
        if (hideHead)
            HideHead(headBone);
        else
            ShowHead();
    }

    /// <summary>
    /// Stops drawing what hangs on the head bone (head, helmet, goggles, accessories) so it doesn't fill the
    /// view. This uses Renderer.forceRenderingOff, a switch of its own: the renderers' enabled flags, which
    /// the game and other mods (Hank's replay POV hides the head too) set for their own reasons, are never
    /// touched, so giving the head back can't leave anything switched off.
    /// </summary>
    void HideHead(nint headBone)
    {
        if (headBone == 0)
            return;
        if (headBone != hiddenHead || hidden.Any(item => Unity.IsNull(item.Renderer.Target)))
        {
            ShowHead();
            hiddenHead = headBone;
            var names = new List<string>();
            foreach (var renderer in Unity.GetComponentsInChildren(headBone, Unity.Class("UnityEngine.Renderer"), true))
            {
                if (Unity.IsNull(renderer))
                    continue;
                hidden.Add((new GameRef(renderer), false));
                names.Add(Unity.Name(renderer));
            }
            if (!loggedNames)
            {
                loggedNames = true;
                log($"rider POV: hiding {hidden.Count} head renderer(s): {string.Join(", ", names)}");
            }
        }
        var off = (byte)1;
        foreach (var item in hidden)
            if (!Unity.IsNull(item.Renderer.Target))
                Unity.Call(item.Renderer.Target, "set_forceRenderingOff", (nint)(&off));
    }

    bool loggedNames;

    void ShowHead()
    {
        var on = (byte)0;
        foreach (var (renderer, _) in hidden)
        {
            try
            {
                if (!Unity.IsNull(renderer.Target))
                    Unity.Call(renderer.Target, "set_forceRenderingOff", (nint)(&on));
            }
            catch
            {
            }
            renderer.Dispose();
        }
        hidden.Clear();
        hiddenHead = 0;
    }

    /// <summary>Gives the lens and the head back. The game moves the camera itself again next frame.</summary>
    public void Release()
    {
        Cleanup.Run(ShowHead, () =>
        {
            if (original is { } saved && camera is not null && !Unity.IsNull(camera.Target))
            {
                UnityProperties.Set(camera.Target, "set_fieldOfView", saved.FieldOfView);
                UnityProperties.Set(camera.Target, "set_nearClipPlane", saved.NearClip);
            }
            original = null;
        });
    }

    public void Dispose()
    {
        Cleanup.Run(Release, () => camera?.Dispose(), () => transform?.Dispose());
        camera = transform = null;
        follow = 0;
    }
}
