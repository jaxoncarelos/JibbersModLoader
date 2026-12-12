using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace SlopeVoice;
internal sealed record Player(int Id, string Name);
internal sealed record Roster(int LocalId, Player[] Players, long Time)
{
    internal static readonly Roster Empty = new(-1, [], 0);
    internal string Key => Players.Length == 0 || LocalId < 0 ? "" : Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes("slope-voice/2/" + Players.OrderBy(p=>p.Id).First().Id + "/" + Players.OrderBy(p=>p.Id).First().Name)))[..32];
}
internal static class Protocol
{
    internal const int Maximum = 16384, Header = 9;
    internal static byte[] Encode(byte kind, uint sequence, ReadOnlySpan<byte> body)
    {
        if (kind > 2 || body.Length > Maximum-Header) throw new ArgumentException("Invalid voice frame");
        var result = new byte[Header+body.Length];
        "SV02"u8.CopyTo(result); result[4]=kind;
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(5), sequence);
        body.CopyTo(result.AsSpan(Header)); return result;
    }
    internal static bool Decode(byte[] data, out byte kind, out uint sequence)
    {
        kind=0; sequence=0;
        if(data.Length<Header || data.Length>Maximum || !data.AsSpan(0,4).SequenceEqual("SV02"u8) || data[4]>2) return false;
        kind=data[4]; sequence=BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(5));
        return kind==1 ? data.Length>Header : data.Length==Header;
    }
}
internal sealed class ReceiveGate
{
    long window; int count, bytes; uint last; bool seen;
    internal bool Accept(long now, uint sequence, int length)
    {
        if (seen && unchecked((int)(sequence-last))<=0) return false;
        if (now-window>=1000) {window=now;count=bytes=0;}
        if (++count>40 || (bytes+=length)>96000) return false;
        last=sequence; seen=true; return true;
    }
}
/// <summary>Mic test path: a packet exactly as a listener receives it, run through the listener's checks and decoder.</summary>
internal sealed class VoiceLoopback
{
    readonly ReceiveGate gate=new();
    internal byte[]? Receive(byte[] packet,long now)
    {
        if(!Protocol.Decode(packet,out var kind,out var sequence) || kind!=1 || !gate.Accept(now,sequence,packet.Length))return null;
        return VoiceCodec.Decode(packet.AsSpan(Protocol.Header));
    }
}
