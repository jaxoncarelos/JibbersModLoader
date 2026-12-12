using System.Text.Json;
using System.Text.Json.Nodes;
using Jibbers.Sdk.Multiplayer;

namespace SlopeVoice;
/// <summary>
/// Players you muted, kept by Steam ID (so a name change does not unmute them) and saved beside the mod
/// settings, so mutes survive restarts. Muting only changes your own playback: the muted player is not
/// told and still hears you. Toggle/Clear from any thread; Contains is lock-free for the audio thread.
/// </summary>
internal sealed class PlayerMutes
{
    readonly string? path;readonly Action<string>? log;readonly object gate=new();
    volatile Dictionary<ulong,string> muted;
    internal PlayerMutes(string? path,Action<string>? log=null)
    {
        this.path=path;this.log=log;
        Dictionary<ulong,string> loaded=[];
        try{if(path is not null && File.Exists(path))loaded=Parse(File.ReadAllText(path));}
        catch(Exception e) when (e is IOException or UnauthorizedAccessException){log?.Invoke($"Could not read the muted players list: {e.Message}");}
        muted=loaded;
    }
    internal int Count=>muted.Count;
    internal bool Contains(SteamId id)=>muted.ContainsKey(id.Value);
    /// <summary>Mutes the player if not muted, else unmutes. Returns true when the player is now muted.</summary>
    internal bool Toggle(SteamId id,string name)
    {
        lock(gate)
        {
            var next=new Dictionary<ulong,string>(muted);
            var nowMuted=!next.Remove(id.Value);
            if(nowMuted)next[id.Value]=name;
            muted=next;Save(next);
            return nowMuted;
        }
    }
    /// <summary>Unmutes everyone; returns how many were muted.</summary>
    internal int Clear()
    {
        lock(gate){var count=muted.Count;muted=[];Save(muted);return count;}
    }
    internal static Dictionary<ulong,string> Parse(string json)
    {
        var result=new Dictionary<ulong,string>();
        try
        {
            if(JsonNode.Parse(json)?["muted"] is not JsonArray list)return result;
            foreach(var item in list)
            {
                var idText=item?["steam_id"]?.GetValue<string>();
                if(!ulong.TryParse(idText,out var id) || id==0)continue;
                var name=item?["name"]?.GetValue<string>()??"";
                result[id]=name.Length>64?name[..64]:name;
            }
        }
        catch(Exception e) when (e is JsonException or InvalidOperationException or FormatException){}
        return result;
    }
    internal static string Serialize(IReadOnlyDictionary<ulong,string> list)
    {
        var array=new JsonArray();
        foreach(var (id,name) in list.OrderBy(p=>p.Value,StringComparer.OrdinalIgnoreCase))
            array.Add(new JsonObject{["steam_id"]=id.ToString(),["name"]=name});
        return new JsonObject{["muted"]=array}.ToJsonString(new JsonSerializerOptions{WriteIndented=true});
    }
    void Save(IReadOnlyDictionary<ulong,string> list)
    {
        if(path is null)return;
        try
        {
            var temp=path+".tmp";
            File.WriteAllText(temp,Serialize(list));
            File.Move(temp,path,true);
        }
        catch(Exception e) when (e is IOException or UnauthorizedAccessException){log?.Invoke($"Could not save the muted players list: {e.Message}");}
    }
}
