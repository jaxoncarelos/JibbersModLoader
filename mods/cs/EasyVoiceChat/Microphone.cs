using System.Buffers.Binary;

namespace SlopeVoice;
internal static class MicModes
{
    internal const string Muted="Muted",PushToTalk="Push to Talk",VoiceActivated="Voice Activated",AlwaysOn="Always On";
    /// <summary>Open-mic modes capture without a key; Voice Activated only sends when you speak.</summary>
    internal static bool OpenMic(string mode)=>mode is VoiceActivated or AlwaysOn;
}
internal static class MicPolicy
{
    /// <summary>Level (RMS of PCM16) above which a frame counts as speech for the green icons.</summary>
    internal const float SpeakingLevel=0.008f;
    internal static bool Capture(string mode,bool focused,bool typing,bool held) => MicModes.OpenMic(mode) || mode==MicModes.PushToTalk && focused && !typing && held;
    internal static float Level(ReadOnlySpan<byte> pcm)
    {
        if(pcm.Length<2)return 0;double sum=0;
        for(var i=0;i+1<pcm.Length;i+=2){double v=BinaryPrimitives.ReadInt16LittleEndian(pcm[i..])/32768.0;sum+=v*v;}
        return (float)Math.Sqrt(sum/(pcm.Length/2));
    }
}
/// <summary>
/// Push to talk keeps sending for a moment after the key is released, so the end of the last word is
/// not cut off. Losing focus or starting to type stops it at once.
/// </summary>
internal sealed class PushToTalkLatch(long tailMs=250)
{
    long releasedAt=long.MinValue;bool held;
    internal bool Update(long now,bool down,bool allowed)
    {
        if(!allowed){held=false;releasedAt=long.MinValue;return false;}
        if(down){held=true;return true;}
        if(held){held=false;releasedAt=now;}
        return releasedAt!=long.MinValue && now-releasedAt<tailMs;
    }
}
/// <summary>
/// Voice activation for 50 ms frames: opens when a frame is louder than the threshold, also sends the
/// frame just before it (pre-roll) and stays open about half a second after you stop (hangover), so
/// words are not clipped at either end.
/// </summary>
internal sealed class VoiceGate
{
    internal const int HangoverFrames=9;
    byte[]? previous;int remaining;bool previousSent;
    internal bool IsOpen=>remaining>0;
    /// <summary>The RMS threshold for a sensitivity from 0 (only loud speech) to 1 (picks up whispers).</summary>
    internal static float Threshold(double sensitivity)
    {
        var s=Math.Clamp(double.IsFinite(sensitivity)?sensitivity:0.6,0,1);
        return (float)Math.Pow(10,(-20-35*s)/20); // -20 dBFS .. -55 dBFS
    }
    internal void Process(byte[] pcm,float level,float threshold,List<byte[]> send)
    {
        if(level>=threshold)
        {
            if(remaining==0 && previous is not null && !previousSent)send.Add(previous);
            remaining=HangoverFrames+1;
        }
        var sent=remaining>0;
        if(sent){send.Add(pcm);remaining--;}
        previous=pcm;previousSent=sent;
    }
    internal void Reset(){previous=null;remaining=0;previousSent=false;}
}
/// <summary>Playback volume applied to the samples, so it never changes the game's own volume.</summary>
internal static class Gain
{
    internal static void Apply(Span<byte> pcm,float gain)
    {
        gain=float.IsFinite(gain)?Math.Clamp(gain,0,2):0;
        if(Math.Abs(gain-1)<0.001f)return;
        for(var i=0;i+1<pcm.Length;i+=2)
        {
            var value=BinaryPrimitives.ReadInt16LittleEndian(pcm[i..])*gain;
            BinaryPrimitives.WriteInt16LittleEndian(pcm[i..],(short)Math.Clamp(MathF.Round(value),short.MinValue,short.MaxValue));
        }
    }
}
// Independent 8-bit mu-law samples at 16 kHz. Packets need no previous codec state.
internal static class VoiceCodec
{
    internal static byte[] Encode(ReadOnlySpan<byte> pcm)
    {
        if(pcm.Length%2!=0 || pcm.Length>16000)throw new ArgumentException("Invalid PCM frame");
        var encoded=new byte[pcm.Length/2];
        for(var i=0;i<encoded.Length;i++)
        {
            int sample=BinaryPrimitives.ReadInt16LittleEndian(pcm[(i*2)..]);
            int sign=sample<0?128:0;sample=Math.Min(Math.Abs(sample),32635)+132;
            int exponent=7;for(int mask=0x4000;exponent>0 && (sample&mask)==0;mask>>=1)exponent--;
            int mantissa=(sample>>(exponent+3))&15;
            encoded[i]=(byte)~(sign|(exponent<<4)|mantissa);
        }
        return encoded;
    }
    internal static byte[]? Decode(ReadOnlySpan<byte> encoded)
    {
        if(encoded.Length is 0 or >8000)return null;
        var pcm=new byte[encoded.Length*2];
        for(var i=0;i<encoded.Length;i++)
        {
            int value=(~encoded[i])&255;int sample=(((value&15)<<3)+132)<<((value>>4)&7);sample-=132;
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i*2),(short)((value&128)!=0?-sample:sample));
        }
        return pcm;
    }
}
/// <summary>Which capture endpoint a saved microphone choice opens.</summary>
internal static class DeviceChoice
{
    /// <summary>The endpoint id ("" = Windows default) and whether the saved device is missing and the default stands in.</summary>
    internal static (string Endpoint,bool Fallback) Resolve(string selected,IReadOnlyDictionary<string,string> devices)
    {
        if(selected.Length==0 || selected==Microphone.Default)return ("",false);
        return devices.TryGetValue(selected,out var id) && id.Length>0?(id,false):("",true);
    }
}
