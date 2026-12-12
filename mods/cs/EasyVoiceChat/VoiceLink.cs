using Jibbers.Sdk.Multiplayer;

namespace SlopeVoice;
/// <summary>
/// The network side of voice for one player: the server's voice room, the hello/ack handshake that tells
/// each player who is listening, and audio packets in and out. It touches no audio device, so two of
/// these can be run against each other in tests. Voice thread only.
/// </summary>
internal sealed class VoiceLink(ISteamBackend steam,Func<long>? clock=null) : IDisposable
{
    readonly VoiceRoom room=new(steam,clock);
    readonly Dictionary<SteamId,long> acks=[],controls=[],speaking=[];
    readonly Dictionary<SteamId,ReceiveGate> gates=[];
    readonly List<(SteamId From,byte[] Data)> incoming=[];
    uint sequence;long nextHello;
    internal VoiceRoom Room=>room;
    /// <summary>One step: update the room, answer hellos, take in audio, and say hello once a second.</summary>
    /// <param name="heard">Called with each accepted, decoded audio frame, before any player mute is applied.</param>
    internal void Tick(Roster roster,bool canHear,bool micMuted,long now,Action<SteamId,byte[]> heard)
    {
        room.Tick(roster,canHear,micMuted);
        foreach(var gone in acks.Keys.Concat(gates.Keys).Concat(controls.Keys).Concat(speaking.Keys).Distinct().Except(room.KnownPeers.Keys).ToArray())
        {acks.Remove(gone);gates.Remove(gone);controls.Remove(gone);speaking.Remove(gone);}
        incoming.Clear();steam.Receive(incoming,32);
        foreach(var (from,data) in incoming)
        {
            if(!room.KnownPeers.ContainsKey(from) || !Protocol.Decode(data,out var kind,out var seq))continue;
            if(kind==0)
            {
                // Hello: answer (at most twice a second) when we are listening, so the sender sends us audio.
                if(canHear && (!controls.TryGetValue(from,out var last) || now-last>=500))
                {steam.Send(from,Protocol.Encode(2,0,[]),false);controls[from]=now;}
                continue;
            }
            if(kind==2){acks[from]=now;continue;}
            if(!canHear)continue;
            if(!gates.TryGetValue(from,out var gate))gates[from]=gate=new();
            if(!gate.Accept(now,seq,data.Length))continue;
            var pcm=VoiceCodec.Decode(data.AsSpan(Protocol.Header));if(pcm is null)continue;
            if(MicPolicy.Level(pcm)>MicPolicy.SpeakingLevel)speaking[from]=now+300;
            heard(from,pcm);
        }
        if(now>=nextHello)
        {nextHello=now+1000;foreach(var peer in room.Peers.Keys)steam.Send(peer,Protocol.Encode(0,0,[]),false);}
    }
    /// <summary>Players who answered a hello in the last 4 s: they are listening, so audio goes to them.</summary>
    internal KeyValuePair<SteamId,int>[] Listeners(long now)=>room.Peers.Where(p=>acks.TryGetValue(p.Key,out var seen) && now-seen<4000).ToArray();
    /// <summary>Client ids of the players heard speaking in the last 0.3 s.</summary>
    internal int[] SpeakingIds(long now)=>room.KnownPeers.Where(p=>speaking.TryGetValue(p.Key,out var until) && until>now).Select(p=>p.Value).ToArray();
    /// <summary>Encodes one 50 ms frame, sends it to the listeners, and returns the packet (the mic test plays it back).</summary>
    internal byte[] Send(byte[] frame,IEnumerable<KeyValuePair<SteamId,int>> listeners)
    {
        var packet=Protocol.Encode(1,++sequence,VoiceCodec.Encode(frame));
        foreach(var peer in listeners)steam.Send(peer.Key,packet,false);
        return packet;
    }
    public void Dispose()=>room.Dispose();
}
