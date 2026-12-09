using System.Runtime.InteropServices;
using Jibbers.Sdk;
using Jibbers.Sdk.Interop;

namespace JibCam.Integration;

/// <summary>
/// Copies textures from the GPU without stopping the game (Unity's AsyncGPUReadback): a request is
/// made one frame and its pixels picked up a frame or few later, where ReadPixels would make the
/// game wait for the GPU every time. Polled, no callbacks. Main thread only.
/// </summary>
internal sealed unsafe class GpuReadback
{
    public const int Bgra32 = 14; // TextureFormat.BGRA32: what Windows' encoders take

    // AsyncGPUReadbackRequest: a native pointer and a version.
    [StructLayout(LayoutKind.Sequential)]
    struct Handle { public nint Ptr; public int Version; }

    /// <summary>One request in flight. The caller's tag rides along.</summary>
    public sealed class Pending
    {
        internal readonly nint Self = (nint)NativeMemory.AllocZeroed(32);
        public long Time;
        public int Width, Height;
        public object? Tag;
        internal void Free() => NativeMemory.Free((void*)Self);
    }

    readonly Il2CppMethod request, done, hasError, data, size;
    public bool Supported { get; }

    public GpuReadback()
    {
        try
        {
            var supported = Unity.CallStatic(Unity.Class("UnityEngine.SystemInfo"), "get_supportsAsyncGPUReadback");
            var api = Unity.Class("UnityEngine.Rendering.AsyncGPUReadback");
            request = api.Method("Request", "UnityEngine.Texture", "System.Int32", "UnityEngine.TextureFormat", "System.Action<UnityEngine.Rendering.AsyncGPUReadbackRequest>");
            var r = Unity.Class("UnityEngine.Rendering.AsyncGPUReadbackRequest");
            done = r.Method("get_done", 0);
            hasError = r.Method("get_hasError", 0);
            data = r.Method("GetDataRaw", 1);
            size = r.Method("get_layerDataSize", 0);
            Supported = supported != 0 && Il2Cpp.Unbox<bool>(supported)
                && !request.IsNull && !done.IsNull && !hasError.IsNull && !data.IsNull && !size.IsNull;
        }
        catch (Exception e) when (e is Il2CppException or InvalidOperationException or MissingMethodException)
        {
            Supported = false;
        }
    }

    /// <summary>Asks for <paramref name="texture"/>'s pixels as BGRA32 (rows bottom-up, as Unity keeps them).</summary>
    public Pending Request(nint texture, int width, int height, long time, object? tag)
    {
        int mip = 0, format = Bgra32;
        var boxed = request.Invoke(0, texture, (nint)(&mip), (nint)(&format), 0);
        if (boxed == 0) throw new InvalidOperationException("AsyncGPUReadback.Request returned nothing");
        var p = new Pending { Time = time, Width = width, Height = height, Tag = tag };
        *(Handle*)p.Self = *(Handle*)Il2CppApi.object_unbox(boxed);
        return p;
    }

    public enum State { Waiting, Ready, Failed }

    /// <summary>Where a request is. Ready: <paramref name="pixels"/> holds its bytes for this frame only (copy them now).</summary>
    public State Poll(Pending p, out nint pixels, out int length)
    {
        pixels = 0;
        length = 0;
        if (Il2Cpp.Unbox<bool>(hasError.Invoke(p.Self))) return State.Failed;
        if (!Il2Cpp.Unbox<bool>(done.Invoke(p.Self))) return State.Waiting;
        var layer = 0;
        pixels = Il2Cpp.Unbox<nint>(data.Invoke(p.Self, (nint)(&layer)));
        length = Il2Cpp.Unbox<int>(size.Invoke(p.Self));
        return pixels == 0 || length <= 0 ? State.Failed : State.Ready;
    }

    public static void Release(Pending p) => p.Free();
}
