using Jibbers.Sdk;
using Jibbers.Sdk.Interop;

namespace SlopeVoice;
/// <summary>
/// Reads the game's player list (NetPlayers) by type shape, never by obfuscated names or offsets, and
/// keeps each remote player's nameplate (WorldPrompt) for the talking icons. Read-only: it never
/// sends anything through the game's networking or changes another player. Main thread only.
/// </summary>
internal sealed unsafe class GamePlayers : IDisposable
{
    Il2CppClass managerClass,netManagerClass;
    Il2CppField playersField,promptField,networkField,connectionField,clientIdField;
    Il2CppMethod nameMethod;
    bool initialized;
    GameRef? manager,netManager;
    long nextManagerFind,nextNetFind;
    readonly Dictionary<int,GameRef> prompts=[];
    /// <summary>Client id -> that player's nameplate component, for players on this server.</summary>
    internal IReadOnlyDictionary<int,GameRef> Prompts=>prompts;
    void Initialize()
    {
        if(initialized)return;
        managerClass=Il2Cpp.RequireClass("Assembly-CSharp.dll","NetPlayers");
        var candidates=new List<(Il2CppField Dictionary,Il2CppField Prompt)>();
        foreach(var field in managerClass.Fields.Where(f=>!f.IsStatic && f.TypeName.StartsWith("System.Collections.Generic.Dictionary<System.Int32,")))
        {
            var get=field.TypeClass.Method("get_Item",1);
            if(get.IsNull)continue;
            var valueClass=new Il2CppClass(Il2CppApi.class_from_type(Il2CppApi.method_get_return_type(get.Ptr)));
            foreach(var prompt in valueClass.Fields.Where(f=>!f.IsStatic && f.TypeName=="WorldPrompt")) candidates.Add((field,prompt));
        }
        if(candidates.Count!=1)throw new InvalidOperationException("Cannot identify remote player roster in this build");
        (playersField,promptField)=candidates[0];
        nameMethod=managerClass.Method("Name","System.Int32");
        if(nameMethod.IsNull)throw new InvalidOperationException("Cannot read player names in this build");
        netManagerClass=Il2Cpp.RequireClass("Assembly-CSharp.dll","NetManager");
        networkField=netManagerClass.Fields.Single(f=>!f.IsStatic && f.TypeName=="FishNet.Managing.NetworkManager");
        initialized=true;
    }
    /// <summary>A cached scene object; searched for again (at most once a second) only after it is destroyed.</summary>
    static nint Live(ref GameRef? cache,Il2CppClass type,ref long next,long now)
    {
        if(cache is not null)
        {
            var target=cache.Target;
            if(!Unity.IsNull(target))return target;
            cache.Dispose();cache=null;
        }
        if(now<next)return 0;
        next=now+1000;
        var found=Unity.FindObjects(type).FirstOrDefault(p=>!Unity.IsNull(p));
        if(found==0)return 0;
        cache=new GameRef(found);return found;
    }
    /// <summary>Forget cached scene objects (scene change).</summary>
    internal void Invalidate(){manager?.Dispose();manager=null;netManager?.Dispose();netManager=null;nextManagerFind=nextNetFind=0;ClearPrompts();}
    internal Roster Refresh(long now)
    {
        Initialize();
        var current=Live(ref manager,managerClass,ref nextManagerFind,now);
        var local=current==0?-1:LocalId(now);
        if(current==0 || local<0){ClearPrompts();return Roster.Empty;}
        var dictionary=playersField.GetObject(current);
        if(dictionary==0){ClearPrompts();return Roster.Empty;}
        var type=Il2Cpp.ClassOf(dictionary);
        var count=type.Method("get_Count",0).Invoke<int>(dictionary);
        if(count<0 || count>250)throw new InvalidOperationException("Unexpected player count");
        using var keys=new GameRef(type.Method("get_Keys",0).Invoke(dictionary));
        using var array=new GameRef(Il2Cpp.NewArray(Il2Cpp.RequireClass("mscorlib.dll","System.Int32"),count));
        var zero=0;
        Il2Cpp.ClassOf(keys.Target).Method("CopyTo",2).Invoke(keys.Target,array.Target,(nint)(&zero));
        var remote=Il2Cpp.ArrayValues<int>(array.Target).ToHashSet();
        var getItem=type.Method("get_Item",1);
        var rows=new List<Player>();var seen=new HashSet<int>();
        foreach(var key in remote.Append(local).Distinct())
        {
            var id=key; var display=Il2Cpp.ReadString(nameMethod.Invoke(current,(nint)(&id)));
            if(string.IsNullOrWhiteSpace(display))continue;
            rows.Add(new(id,display));
            if(id==local || !remote.Contains(id))continue;
            try
            {
                var entry=getItem.Invoke(dictionary,(nint)(&id));
                var prompt=entry==0?0:promptField.GetObject(entry);
                if(Unity.IsNull(prompt))continue;
                seen.Add(id);
                if(!prompts.TryGetValue(id,out var kept) || kept.Target!=prompt){kept?.Dispose();prompts[id]=new GameRef(prompt);}
            }
            catch(Il2CppException){}
        }
        foreach(var gone in prompts.Keys.Where(id=>!seen.Contains(id)).ToArray()){prompts[gone].Dispose();prompts.Remove(gone);}
        return new(local,rows.ToArray(),Environment.TickCount64);
    }
    int LocalId(long now)
    {
        // FishNet exposes Connection and ClientId as fields, not property getters.
        var owner=Live(ref netManager,netManagerClass,ref nextNetFind,now);
        if(owner==0)return -1;
        var network=networkField.GetObject(owner); if(Unity.IsNull(network))return -1;
        if(!Unity.Call<bool>(network,"get_IsClientStarted"))return -1;
        var clients=Unity.Call(network,"get_ClientManager");
        if(clients==0)return -1;
        if(connectionField.IsNull)connectionField=Il2Cpp.ClassOf(clients).Fields.Single(f=>f.Name=="Connection" && f.TypeName=="FishNet.Connection.NetworkConnection");
        var connection=connectionField.GetObject(clients);
        if(connection==0)return -1;
        if(clientIdField.IsNull)clientIdField=Il2Cpp.ClassOf(connection).Fields.Single(f=>f.Name=="ClientId" && f.TypeName=="System.Int32");
        return clientIdField.Get<int>(connection);
    }
    void ClearPrompts(){foreach(var item in prompts.Values)item.Dispose();prompts.Clear();}
    public void Dispose()=>Invalidate();
}
