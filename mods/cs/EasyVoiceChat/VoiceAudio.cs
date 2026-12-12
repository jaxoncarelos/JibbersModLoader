using System.Runtime.InteropServices;

namespace SlopeVoice;
/// <summary>
/// Jitter buffer for one speaker. While audio is playing, frames go straight to the device. After a
/// gap, the first frames wait until about 100 ms is buffered (or 120 ms has passed), so uneven network
/// timing does not turn into crackles. More than 400 ms queued drops new frames to bound the delay.
/// </summary>
internal sealed class PlaybackQueue
{
    internal const int Prebuffer=3200,MaxQueued=12800;
    internal const long PrebufferWait=120;
    readonly List<byte[]> held=[];int heldBytes;long heldSince;
    internal int HeldBytes=>heldBytes;
    internal int Dropped{get;private set;}
    /// <param name="queued">Bytes the device has not finished playing.</param>
    internal void Offer(byte[] pcm,long now,int queued,List<byte[]> submit)
    {
        if(queued+heldBytes+pcm.Length>MaxQueued){Dropped++;return;}
        if(queued>0 && held.Count==0){submit.Add(pcm);return;}
        if(held.Count==0)heldSince=now;
        held.Add(pcm);heldBytes+=pcm.Length;
        Release(now,queued,submit);
    }
    internal void Poll(long now,int queued,List<byte[]> submit)=>Release(now,queued,submit);
    void Release(long now,int queued,List<byte[]> submit)
    {
        if(held.Count==0)return;
        if(queued>0 || heldBytes>=Prebuffer || now-heldSince>=PrebufferWait){submit.AddRange(held);held.Clear();heldBytes=0;}
    }
}
internal sealed class VoiceOutput : IDisposable
{
    [StructLayout(LayoutKind.Sequential,Pack=2)]
    struct Format {public ushort Tag, Channels; public uint Rate, Bytes; public ushort Align, Bits, Extra;}
    [StructLayout(LayoutKind.Sequential)]
    struct Header {public nint Data;public uint Length, Recorded;public nuint User;public uint Flags, Loops;public nint Next;public nuint Reserved;}
    [DllImport("winmm.dll")] static extern uint waveOutOpen(out nint handle,uint device,ref Format format,nint callback,nint instance,uint flags);
    [DllImport("winmm.dll")] static extern uint waveOutPrepareHeader(nint handle,nint header,uint size);
    [DllImport("winmm.dll")] static extern uint waveOutWrite(nint handle,nint header,uint size);
    [DllImport("winmm.dll")] static extern uint waveOutUnprepareHeader(nint handle,nint header,uint size);
    [DllImport("winmm.dll")] static extern uint waveOutReset(nint handle);
    [DllImport("winmm.dll")] static extern uint waveOutClose(nint handle);
    readonly List<(nint Header,nint Data,int Length)> pending=[];
    readonly PlaybackQueue queue=new();readonly List<byte[]> submit=[];
    nint handle; static readonly uint HeaderSize=(uint)Marshal.SizeOf<Header>();
    internal int Dropped=>queue.Dropped;
    /// <summary>True once Dispose has released the device.</summary>
    internal bool Closed=>handle==0;
    internal VoiceOutput()
    {
        if(!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("This voice mod currently supports Windows");
        var format=new Format{Tag=1,Channels=1,Rate=16000,Bytes=32000,Align=2,Bits=16};
        Check(waveOutOpen(out handle,uint.MaxValue,ref format,0,0,0));
    }
    static void Check(uint code){if(code!=0) throw new InvalidOperationException($"Voice output error {code}");}
    int Queued{get{var total=0;foreach(var p in pending)total+=p.Length;return total;}}
    /// <summary>Queues decoded PCM (changed in place by <paramref name="gain"/>, 0 to 2).</summary>
    internal void Play(byte[] samples,float gain,long now)
    {
        Pump(now);
        if(samples.Length==0 || samples.Length>16000 || samples.Length%2!=0) return;
        // Volume is applied to the samples. waveOutSetVolume would change the whole game's volume in the Windows mixer.
        Gain.Apply(samples,gain);
        queue.Offer(samples,now,Queued,submit);Submit();
    }
    internal void Pump(long now){FreeDone();queue.Poll(now,Queued,submit);Submit();}
    void FreeDone()
    {
        for(var i=pending.Count-1;i>=0;i--)
        {
            var item=pending[i];
            if((Marshal.PtrToStructure<Header>(item.Header).Flags&1)==0)continue;
            if(waveOutUnprepareHeader(handle,item.Header,HeaderSize)!=0)continue;
            Marshal.FreeHGlobal(item.Header);Marshal.FreeHGlobal(item.Data);pending.RemoveAt(i);
        }
    }
    void Submit()
    {
        if(submit.Count==0)return;
        try{foreach(var samples in submit)Write(samples);}
        finally{submit.Clear();}
    }
    void Write(byte[] samples)
    {
        var data=Marshal.AllocHGlobal(samples.Length);
        var header=Marshal.AllocHGlobal((int)HeaderSize);
        bool prepared=false;
        try
        {
            Marshal.Copy(samples,0,data,samples.Length);
            Marshal.StructureToPtr(new Header{Data=data,Length=(uint)samples.Length},header,false);
            Check(waveOutPrepareHeader(handle,header,HeaderSize)); prepared=true;
            Check(waveOutWrite(handle,header,HeaderSize));
            pending.Add((header,data,samples.Length));
        }
        catch {if(prepared)waveOutUnprepareHeader(handle,header,HeaderSize);Marshal.FreeHGlobal(header);Marshal.FreeHGlobal(data);throw;}
    }
    public void Dispose()
    {
        if(handle==0)return;
        waveOutReset(handle);
        // After a reset WinMM hands every queued buffer back; give it a moment so the device is always closed.
        for(var i=0;i<20 && pending.Count>0;i++){FreeDone();if(pending.Count>0)Thread.Sleep(5);}
        if(pending.Count==0 && waveOutClose(handle)==0)handle=0;
    }
}
