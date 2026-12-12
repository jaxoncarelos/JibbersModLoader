using System.Runtime.InteropServices;
using System.Buffers.Binary;

namespace SlopeVoice;
// Core Audio endpoint IDs keep a selection tied to its device across reordering.
internal sealed unsafe class Microphone : IDisposable
{
    internal const string Default="Windows default microphone";
    static readonly Guid EnumeratorClass=new("BCDE0395-E52F-467C-8E3D-C4579291692E"),EnumeratorInterface=new("A95664D2-9614-4F35-A746-DE8DB63617E6"),AudioInterface=new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"),CaptureInterface=new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
    [DllImport("ole32.dll")]static extern int CoInitializeEx(nint reserved,uint mode);
    [DllImport("ole32.dll")]static extern void CoUninitialize();
    [DllImport("ole32.dll")]static extern int CoCreateInstance(in Guid cls,nint outer,uint context,in Guid iid,out nint value);
    [DllImport("ole32.dll")]static extern int PropVariantClear(nint value);
    nint audio,capture;bool uninitialize;
    int channels,bits,rate,align;bool floating;
    readonly PcmResampler converter;
    static nint Method(nint value,int slot)=>(*(nint**)value)[slot];
    static void Release(ref nint value){if(value!=0){((delegate* unmanaged[Stdcall]<nint,uint>)Method(value,2))(value);value=0;}}
    static void Check(int result){Marshal.ThrowExceptionForHR(result);}
    static bool Init(){int result=CoInitializeEx(0,0);if(result<0 && result!=unchecked((int)0x80010106))Check(result);return result>=0;}
    static nint Enumerator(){Check(CoCreateInstance(EnumeratorClass,0,1,EnumeratorInterface,out var value));return value;}
    /// <summary>Errors Windows audio can report while listing devices. Listing never fails the mod: a broken device is skipped, and with no list at all only the Windows default is offered.</summary>
    static bool ListingError(Exception e)=>e is COMException or InvalidOperationException or UnauthorizedAccessException or ArgumentException or FileNotFoundException or NotSupportedException or NotImplementedException;
    internal static Dictionary<string,string> Devices()
    {
        var result=new Dictionary<string,string>{{Default,""}};
        if(!OperatingSystem.IsWindows())return result;
        try{ListDevices(result);}catch(Exception e) when (ListingError(e)){}
        return result;
    }
    static void ListDevices(Dictionary<string,string> result)
    {
        bool initialized=Init();nint enumerator=0,collection=0;
        try
        {
            enumerator=Enumerator();nint list=0;
            Check(((delegate* unmanaged[Stdcall]<nint,int,uint,nint*,int>)Method(enumerator,3))(enumerator,1,1,&list));collection=list;
            uint count=0;Check(((delegate* unmanaged[Stdcall]<nint,uint*,int>)Method(collection,3))(collection,&count));
            for(uint index=0;index<Math.Min(count,64);index++)
            {
                nint device=0,store=0,id=0,variant=Marshal.AllocCoTaskMem(24);
                try
                {
                    new Span<byte>((void*)variant,24).Clear();
                    Check(((delegate* unmanaged[Stdcall]<nint,uint,nint*,int>)Method(collection,4))(collection,index,&device));
                    Check(((delegate* unmanaged[Stdcall]<nint,nint*,int>)Method(device,5))(device,&id));
                    string endpoint=Marshal.PtrToStringUni(id)??"";
                    Check(((delegate* unmanaged[Stdcall]<nint,uint,nint*,int>)Method(device,4))(device,0,&store));
                    var key=new PropertyKey{Id=new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),Index=14};
                    Check(((delegate* unmanaged[Stdcall]<nint,PropertyKey*,nint,int>)Method(store,5))(store,&key,variant));
                    string name=Marshal.ReadInt16(variant)==31?Marshal.PtrToStringUni(Marshal.ReadIntPtr(variant,8))??"Microphone":"Microphone";
                    string label=name;
                    if(result.ContainsKey(label))label=name+" ["+endpoint+"]";
                    if(endpoint.Length>0)result[label]=endpoint;
                }
                catch(Exception e) when (ListingError(e)){}
                finally{PropVariantClear(variant);Marshal.FreeCoTaskMem(variant);if(id!=0)Marshal.FreeCoTaskMem(id);Release(ref store);Release(ref device);}
            }
        }
        finally{Release(ref collection);Release(ref enumerator);if(initialized)CoUninitialize();}
    }
    [StructLayout(LayoutKind.Sequential)]struct PropertyKey{public Guid Id;public uint Index;}
    internal Microphone(string endpoint)
    {
        uninitialize=Init();nint enumerator=0,device=0,format=0;
        try
        {
            enumerator=Enumerator();
            if(endpoint.Length==0)Check(((delegate* unmanaged[Stdcall]<nint,int,int,nint*,int>)Method(enumerator,4))(enumerator,1,1,&device));
            else{fixed(char* name=endpoint)Check(((delegate* unmanaged[Stdcall]<nint,char*,nint*,int>)Method(enumerator,5))(enumerator,name,&device));}
            Guid iid=AudioInterface;nint client=0;
            Check(((delegate* unmanaged[Stdcall]<nint,Guid*,uint,nint,nint*,int>)Method(device,3))(device,&iid,23,0,&client));audio=client;
            Check(((delegate* unmanaged[Stdcall]<nint,nint*,int>)Method(audio,8))(audio,&format));
            int tag=Marshal.ReadInt16(format)&65535;channels=Marshal.ReadInt16(format,2);rate=Marshal.ReadInt32(format,4);align=Marshal.ReadInt16(format,12);bits=Marshal.ReadInt16(format,14);
            if(tag==65534){if(Marshal.ReadInt16(format,16)<22)throw new InvalidOperationException("Invalid microphone format");tag=Marshal.ReadInt32(format,24);}
            floating=tag==3;
            if(channels<1 || channels>32 || rate<8000 || rate>192000 || align!=channels*(bits/8) || !(floating && bits==32 || tag==1 && bits is 16 or 24 or 32))throw new InvalidOperationException("Unsupported microphone format; choose another input.");
            converter=new PcmResampler(rate,channels,bits,floating);
            Check(((delegate* unmanaged[Stdcall]<nint,int,uint,long,long,nint,nint,int>)Method(audio,3))(audio,0,0,2000000,0,format,0));
            iid=CaptureInterface;nint reader=0;
            Check(((delegate* unmanaged[Stdcall]<nint,Guid*,nint*,int>)Method(audio,14))(audio,&iid,&reader));capture=reader;
            Check(((delegate* unmanaged[Stdcall]<nint,int>)Method(audio,10))(audio));
        }
        catch{Dispose();throw;}
        finally{if(format!=0)Marshal.FreeCoTaskMem(format);Release(ref device);Release(ref enumerator);}
    }
    internal List<byte[]> Read()
    {
        var result=new List<byte[]>();
        for(var i=0;i<32;i++)
        {
            uint available=0;Check(((delegate* unmanaged[Stdcall]<nint,uint*,int>)Method(capture,5))(capture,&available));if(available==0)break;
            nint data=0;uint count=0,flags=0;
            Check(((delegate* unmanaged[Stdcall]<nint,nint*,uint*,uint*,ulong*,ulong*,int>)Method(capture,3))(capture,&data,&count,&flags,null,null));
            try
            {
                if(count>rate)throw new InvalidOperationException("Oversized microphone buffer");
                if((flags&1)!=0)converter.Reset();
                converter.Append((flags&2)!=0?default:new ReadOnlySpan<byte>((void*)data,checked((int)count*align)),(int)count,(flags&2)!=0,result);
            }
            finally{Check(((delegate* unmanaged[Stdcall]<nint,uint,int>)Method(capture,4))(capture,count));}
        }
        return result;
    }
    public void Dispose()
    {
        if(audio!=0)((delegate* unmanaged[Stdcall]<nint,int>)Method(audio,11))(audio);
        Release(ref capture);Release(ref audio);if(uninitialize){CoUninitialize();uninitialize=false;}
    }
}
internal sealed class PcmResampler(int rate,int channels,int bits,bool floating)
{
    readonly byte[] pending=new byte[1600];int used,phase,samples;double sum;
    internal void Reset(){used=phase=samples=0;sum=0;}
    internal void Append(ReadOnlySpan<byte> data,int frames,bool silent,List<byte[]> result)
    {
        var stride=channels*(bits/8);
        if(frames<0 || frames>rate || !silent && data.Length!=frames*stride)throw new ArgumentException("Invalid capture buffer");
        for(var frame=0;frame<frames;frame++)
        {
            double mono=0;
            if(!silent)for(var channel=0;channel<channels;channel++)
            {
                var p=data[(frame*stride+channel*(bits/8))..];
                double sample=floating?BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(p)):bits==16?BinaryPrimitives.ReadInt16LittleEndian(p)/32768.0:bits==24?((p[0]<<8)|(p[1]<<16)|(p[2]<<24))/2147483648.0:BinaryPrimitives.ReadInt32LittleEndian(p)/2147483648.0;
                mono+=double.IsFinite(sample)?Math.Clamp(sample,-1,1):0;
            }
            mono/=channels;sum+=mono;samples++;phase+=16000;
            while(phase>=rate)
            {
                phase-=rate;short value=(short)Math.Clamp(Math.Round(sum/Math.Max(samples,1)*32767),short.MinValue,short.MaxValue);
                BinaryPrimitives.WriteInt16LittleEndian(pending.AsSpan(used),value);used+=2;
                if(used==pending.Length){result.Add(pending.ToArray());used=0;}
            }
            if(phase<16000){sum=0;samples=0;}
        }
    }
}
