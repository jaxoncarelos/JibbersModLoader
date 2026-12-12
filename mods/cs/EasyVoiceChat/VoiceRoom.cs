using Jibbers.Sdk.Multiplayer;

namespace SlopeVoice;
internal sealed class VoiceRoom(ISteamBackend steam, Func<long>? clock=null) : IDisposable
{
    long Now => clock?.Invoke() ?? Environment.TickCount64;
    // Network name kept from Slope Voice so 0.2-0.4 players and Easy Voice Chat players find each other.
    const string Key="slope_voice_server_v2";
    enum Operation {None,Search,Create,Join}
    Operation operation; ulong call; SteamId lobby,target; string lobbyKey="", wanted="",opKey="";
    long nextSearch,nextMembers,started; string advertised="",lastWanted="";
    Roster roster=Roster.Empty;
    internal Dictionary<SteamId,int> Peers {get;private set;}=[];
    internal Dictionary<SteamId,int> KnownPeers {get;private set;}=[];
    internal HashSet<int> MutedIds {get;private set;}=[];
    internal string Status {get;private set;}="Waiting for a server";
    /// <summary>True while connected to this server's voice room (even if nobody else has the mod).</summary>
    internal bool InRoom=>lobby.IsValid;
    internal void Tick(Roster current,bool receiving,bool muted=false)
    {
        var now=Now;
        roster=now-current.Time<4000 ? current : Roster.Empty;
        wanted=roster.Key;
        // A new server (or a changed room anchor) searches at once instead of waiting for the next periodic search.
        if(wanted!=lastWanted){lastWanted=wanted;nextSearch=now;}
        if(lobby.IsValid && lobbyKey!=wanted)Leave();
        if(operation==Operation.None && wanted.Length>0 && now>=nextSearch)
        {
            opKey=wanted;call=steam.FindLobbies(Key,wanted);operation=Operation.Search;started=now;nextSearch=now+15000;
        }
        if(operation==Operation.Search && (steam.CallDone(call) || now-started>15000))
        {
            operation=Operation.None;
            if(opKey==wanted && wanted.Length>0)
            {
                var best=steam.FoundLobbies().Where(l=>steam.LobbyData(l,Key)==wanted).OrderBy(l=>l.Value).FirstOrDefault();
                if(best.IsValid && (!lobby.IsValid || best.Value<lobby.Value))
                {Leave();target=best;call=steam.JoinLobby(best);operation=Operation.Join;started=now;}
                else if(!lobby.IsValid)
                {call=steam.CreateInvisibleLobby(250);operation=Operation.Create;started=now;}
            }
        }
        if(operation==Operation.Create)
        {
            var result=steam.LobbyCreated(call,out var created);
            if(result!=CallStatus.Pending)
            {
                operation=Operation.None;
                if(result==CallStatus.Done)
                {
                    if(opKey!=wanted || wanted.Length==0)steam.LeaveLobby(created);
                    // Two players who arrive together both create a room: look again soon so they merge into one.
                    else{steam.SetLobbyData(created,Key,wanted);Enter(created);nextSearch=now+5000;}
                }
                else nextSearch=Math.Min(nextSearch,now+3000);
            }
            else if(now-started>20000){operation=Operation.None;nextSearch=now+3000;}
        }
        if(operation==Operation.Join)
        {
            var result=steam.LobbyEntered(call,out var entered);
            if(result!=CallStatus.Pending || now-started>15000)
            {
                operation=Operation.None;
                if(entered && opKey==wanted && wanted.Length>0)Enter(target); else steam.LeaveLobby(target);
            }
        }
        if(!lobby.IsValid){Status=wanted.Length==0?"Waiting for a server":"Connecting to voice...";return;}
        var local=roster.Players.FirstOrDefault(p=>p.Id==roster.LocalId);
        var advert=$"{roster.LocalId}:{local?.Name}:{receiving}:{muted}";
        if(advert!=advertised)
        {
            steam.SetMemberData(lobby,"sv_id",roster.LocalId.ToString());
            steam.SetMemberData(lobby,"sv_name",local?.Name??"");
            steam.SetMemberData(lobby,"sv_ready",receiving?"1":"0");
            steam.SetMemberData(lobby,"sv_muted",muted?"1":"0");
            advertised=advert;
        }
        if(now<nextMembers)return;
        nextMembers=now+1000;
        var known=new Dictionary<SteamId,int>();var duplicates=new HashSet<int>();
        foreach(var member in steam.Members(lobby))
        {
            if(member==steam.LocalId)continue;
            if(!int.TryParse(steam.MemberData(lobby,member,"sv_id"),out var id) || id==roster.LocalId)continue;
            var name=steam.MemberData(lobby,member,"sv_name");
            if(!roster.Players.Any(p=>p.Id==id && p.Name==name))continue;
            if(duplicates.Contains(id))continue;
            if(known.ContainsValue(id)) {duplicates.Add(id);known=known.Where(p=>p.Value!=id).ToDictionary();continue;}
            known[member]=id;
        }
        var peers=known.Where(p=>steam.MemberData(lobby,p.Key,"sv_ready")=="1").ToDictionary();
        foreach(var gone in KnownPeers.Keys.Except(known.Keys))steam.Close(gone);
        foreach(var member in known.Keys)steam.Accept(member);
        KnownPeers=known;
        MutedIds=known.Where(p=>steam.MemberData(lobby,p.Key,"sv_muted")=="1").Select(p=>p.Value).ToHashSet();
        Peers=peers;Status=known.Count==0?"Voice ready, nobody else here has Easy Voice Chat yet":known.Count==1?"In voice with 1 player":$"In voice with {known.Count} players";
    }
    void Enter(SteamId id){lobby=id;lobbyKey=opKey;advertised="";nextMembers=0;nextSearch=Now+15000;}
    void Leave()
    {
        foreach(var peer in KnownPeers.Keys)steam.Close(peer);
        Peers.Clear();KnownPeers.Clear();MutedIds.Clear();if(lobby.IsValid)steam.LeaveLobby(lobby);lobby=default;lobbyKey="";advertised="";
    }
    public void Dispose(){Leave();if(operation==Operation.Join)steam.LeaveLobby(target);}
}
