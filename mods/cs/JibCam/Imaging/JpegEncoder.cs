using System.Runtime.InteropServices;

namespace JibCam.Imaging;

/// <summary>
/// JPEG encoding with Windows' own imaging library (WIC), on any thread: the phone's picture is
/// encoded off the game's main thread. One encoder per thread (COM objects stay on theirs).
/// Input: BGRA32 rows bottom-up (as Unity reads textures back). No game calls.
/// </summary>
internal sealed unsafe class JpegEncoder : IDisposable
{
    [DllImport("ole32.dll")] static extern int CoInitializeEx(nint reserved, uint flags);
    [DllImport("ole32.dll")] static extern int CoCreateInstance(Guid* clsid, nint outer, uint context, Guid* iid, out nint obj);
    [DllImport("ole32.dll")] static extern int CreateStreamOnHGlobal(nint hglobal, int deleteOnRelease, out nint stream);
    [DllImport("ole32.dll")] static extern int GetHGlobalFromStream(nint stream, out nint hglobal);
    [DllImport("kernel32.dll")] static extern nint GlobalLock(nint h);
    [DllImport("kernel32.dll")] static extern int GlobalUnlock(nint h);

    static readonly Guid ClsidFactory = new("cacaf262-9370-4615-a13b-9f5539da4c0a"), IidFactory = new("ec5ec8a9-c395-4314-9c77-54d7a935ff70");
    static readonly Guid Jpeg = new("19e4a5aa-5662-4fc5-a0c0-1758028e1057"), Bgr24 = new("6fddc324-4e03-4bfe-b185-3d77768dc90c");

    static void** Vt(nint o) => *(void***)o;
    static void Check(int hr, string what) { if (hr < 0) throw new InvalidOperationException($"JPEG {what} failed (0x{hr:X8})"); }
    static void Release(nint o) { if (o != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)Vt(o)[2])(o); }

    readonly nint factory;
    byte[] bgr = Array.Empty<byte>();

    public JpegEncoder()
    {
        CoInitializeEx(0, 0); // multithreaded; S_FALSE if already
        var c = ClsidFactory;
        var i = IidFactory;
        Check(CoCreateInstance(&c, 0, 1, &i, out factory), "imaging factory");
    }

    // PROPBAG2 (x64): dwType, vt, cfType, dwHint, pstrName, clsid.
    [StructLayout(LayoutKind.Sequential)]
    struct PropBag2 { public uint Type; public ushort Vt; public ushort CfType; public uint Hint; public nint Name; public Guid Clsid; }

    /// <summary>Encodes BGRA32 (rows bottom-up) at <paramref name="quality"/> 0..1.</summary>
    public byte[] Encode(ReadOnlySpan<byte> bgra, int w, int h, float quality)
    {
        // BGRA bottom-up to BGR top-down (what the JPEG encoder takes).
        var stride = w * 3;
        if (bgr.Length < stride * h) bgr = new byte[stride * h];
        fixed (byte* src0 = bgra)
        fixed (byte* dst0 = bgr)
            for (var y = 0; y < h; y++)
            {
                var s = src0 + (h - 1 - y) * w * 4;
                var d = dst0 + y * stride;
                for (var x = 0; x < w; x++, s += 4, d += 3) { d[0] = s[0]; d[1] = s[1]; d[2] = s[2]; }
            }

        nint stream = 0, encoder = 0, frame = 0, bag = 0;
        try
        {
            Check(CreateStreamOnHGlobal(0, 1, out stream), "stream");
            var jpeg = Jpeg;
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint, nint*, int>)Vt(factory)[8])(factory, &jpeg, 0, &encoder), "encoder");
            Check(((delegate* unmanaged[Stdcall]<nint, nint, int, int>)Vt(encoder)[3])(encoder, stream, 2), "start"); // WICBitmapEncoderNoCache
            Check(((delegate* unmanaged[Stdcall]<nint, nint*, nint*, int>)Vt(encoder)[10])(encoder, &frame, &bag), "frame");
            fixed (char* name = "ImageQuality")
            {
                var prop = new PropBag2 { Name = (nint)name };
                var variant = stackalloc byte[24];
                *(ushort*)variant = 4; // VT_R4
                *(float*)(variant + 8) = Math.Clamp(quality, 0, 1);
                ((delegate* unmanaged[Stdcall]<nint, uint, PropBag2*, void*, int>)Vt(bag)[4])(bag, 1, &prop, variant);
            }
            Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)Vt(frame)[3])(frame, bag), "frame setup");
            Check(((delegate* unmanaged[Stdcall]<nint, uint, uint, int>)Vt(frame)[4])(frame, (uint)w, (uint)h), "size");
            var format = Bgr24;
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, int>)Vt(frame)[6])(frame, &format), "pixel format");
            if (format != Bgr24) throw new InvalidOperationException("the JPEG encoder wants another pixel format");
            fixed (byte* p = bgr)
                Check(((delegate* unmanaged[Stdcall]<nint, uint, uint, uint, byte*, int>)Vt(frame)[10])(frame, (uint)h, (uint)stride, (uint)(stride * h), p), "pixels");
            Check(((delegate* unmanaged[Stdcall]<nint, int>)Vt(frame)[12])(frame), "frame commit");
            Check(((delegate* unmanaged[Stdcall]<nint, int>)Vt(encoder)[11])(encoder), "commit");

            // How much was written: IStream::Seek(0, STREAM_SEEK_CUR).
            ulong length;
            Check(((delegate* unmanaged[Stdcall]<nint, long, uint, ulong*, int>)Vt(stream)[5])(stream, 0, 1, &length), "size");
            Check(GetHGlobalFromStream(stream, out var hglobal), "memory");
            var mem = GlobalLock(hglobal);
            try
            {
                var result = new byte[(int)length];
                Marshal.Copy(mem, result, 0, result.Length);
                return result;
            }
            finally { GlobalUnlock(hglobal); }
        }
        finally
        {
            Release(bag);
            Release(frame);
            Release(encoder);
            Release(stream);
        }
    }

    public void Dispose() => Release(factory);
}
