using Jibbers.Sdk;
using Jibbers.Sdk.Interop;

namespace SlopeVoice;
/// <summary>
/// Green microphones above the names of players who are talking. Each frame, the player's nameplate
/// text (the name the game draws over their head) is projected to the screen and the icon is placed
/// just above it, on a screen overlay like your own mic. Players whose nameplate the game is hiding
/// (far away, behind the camera) get no icon; the talking list still names them. Main thread only.
/// </summary>
internal sealed unsafe class TalkerMarkers(MicIcons icons,Action<string> log) : IDisposable
{
    const int Max=16;
    const long ResolveEvery=2000,RetryMissing=1000,ScanEvery=2000;
    sealed class Anchor : IDisposable
    {
        internal GameRef? Text;internal string Name="";internal string Source="";internal long Next;
        /// <summary>0 = screen-space overlay canvas (position is already in pixels), 1 = camera canvas, 2 = world space.</summary>
        internal int Space=2;internal GameRef? Camera;
        public void Dispose(){Text?.Dispose();Camera?.Dispose();Text=null;Camera=null;}
    }
    readonly Dictionary<int,Anchor> anchors=[];
    readonly List<MicImage> pool=[];
    readonly List<(string Name,GameRef Text)> plates=[];
    readonly HashSet<string> logged=[];
    PlayerIconOverlay? overlay;
    GameRef? fallbackCamera;long nextCameraSearch,nextScan,nextCleanup;
    Il2CppClass textClass,canvasClass;
    /// <summary>How many icons are on screen now.</summary>
    internal int Visible{get;private set;}
    internal void Draw(IReadOnlyCollection<int> speaking,Func<int,bool> muted,Roster roster,GamePlayers players,long now,bool show)
    {
        var used=0;
        if(show && speaking.Count>0)
        {
            if(textClass.IsNull)textClass=Unity.Class("TMPro.TMP_Text");
            if(canvasClass.IsNull)canvasClass=Unity.Class("UnityEngine.Canvas");
            var screen=Unity.Class("UnityEngine.Screen");
            int width=Il2Cpp.Unbox<int>(Unity.CallStatic(screen,"get_width")),height=Il2Cpp.Unbox<int>(Unity.CallStatic(screen,"get_height"));
            var scale=MarkerPlacement.CanvasScale(width,height);
            var camera=Camera(now);
            foreach(var id in speaking)
            {
                if(used>=Max)break;
                var name=roster.Players.FirstOrDefault(p=>p.Id==id)?.Name;
                if(name is null || id==roster.LocalId)continue;
                try
                {
                    var anchor=Resolve(id,name,players,now);
                    var text=anchor?.Text?.Target??0;
                    if(anchor is null || Unity.IsNull(text) || !Unity.Call<bool>(text,"get_isActiveAndEnabled"))continue;
                    if(!Project(anchor,text,camera,out var top,out var bottom))continue;
                    if(!MarkerPlacement.TryPlace(top,bottom,width,height,scale,out var at,out var size))continue;
                    if(overlay is null || overlay.Dead){DropIcons();overlay=new();}
                    while(pool.Count<=used)pool.Add(new MicImage(icons,overlay.Transform));
                    if(pool[used].Dead){pool[used].Dispose();pool[used]=new MicImage(icons,overlay.Transform);}
                    pool[used].Place(at);pool[used].Show(muted(id)?MicState.Muted:MicState.Speaking,true,size);used++;
                }
                catch(Exception e) when (e is Il2CppException or MissingMethodException or InvalidOperationException or ArgumentException)
                {
                    // One bad nameplate must not leave other icons stuck on screen; log each kind of problem once.
                    if(logged.Add("error|"+e.Message))log($"Talking icon for {name} failed: {e.Message}");
                    if(anchors.Remove(id,out var bad))bad.Dispose();
                }
            }
        }
        for(var i=used;i<pool.Count;i++)pool[i].Show(MicState.Speaking,false);
        Visible=used;
        if(now>=nextCleanup)
        {
            nextCleanup=now+5000;
            foreach(var gone in anchors.Keys.Where(id=>!roster.Players.Any(p=>p.Id==id)).ToArray()){anchors[gone].Dispose();anchors.Remove(gone);}
        }
    }
    /// <summary>The candidate whose nameplate is nearest the middle of the screen (see <see cref="AimPick"/>), or -1.</summary>
    internal int Aimed(IEnumerable<(int Id,string Name)> candidates,GamePlayers players,long now)
    {
        if(textClass.IsNull)textClass=Unity.Class("TMPro.TMP_Text");
        if(canvasClass.IsNull)canvasClass=Unity.Class("UnityEngine.Canvas");
        var screen=Unity.Class("UnityEngine.Screen");
        int width=Il2Cpp.Unbox<int>(Unity.CallStatic(screen,"get_width")),height=Il2Cpp.Unbox<int>(Unity.CallStatic(screen,"get_height"));
        var camera=Camera(now);
        var points=new List<(int,Vector3)>();
        foreach(var (id,name) in candidates)
        {
            try
            {
                var anchor=Resolve(id,name,players,now);
                var text=anchor?.Text?.Target??0;
                if(anchor is null || Unity.IsNull(text) || !Unity.Call<bool>(text,"get_isActiveAndEnabled"))continue;
                if(Project(anchor,text,camera,out var top,out var bottom))points.Add((id,new((top.X+bottom.X)/2,(top.Y+bottom.Y)/2,Math.Min(top.Z,bottom.Z))));
            }
            catch(Exception e) when (e is Il2CppException or MissingMethodException or InvalidOperationException or ArgumentException)
            {if(anchors.Remove(id,out var bad))bad.Dispose();}
        }
        return AimPick.Closest(points,width,height);
    }
    /// <summary>The name text above player <paramref name="id"/>: re-checked every 2 s, since the game may reuse or rebuild nameplates.</summary>
    Anchor? Resolve(int id,string name,GamePlayers players,long now)
    {
        if(anchors.TryGetValue(id,out var anchor) && anchor.Name==name && now<anchor.Next)
            return anchor.Text is not null && !Unity.IsNull(anchor.Text.Target)?anchor:null;
        anchor?.Dispose();
        anchor=new Anchor{Name=name,Next=now+RetryMissing};anchors[id]=anchor;
        nint text=0;var quality=0;var source="";
        // 1. The nameplate the game keeps for this player (its WorldPrompt), preferring the text that is the name.
        if(players.Prompts.TryGetValue(id,out var prompt) && !Unity.IsNull(prompt.Target))
        {
            foreach(var candidate in Unity.GetComponentsInChildren(Unity.Transform(prompt.Target),textClass,true))
            {
                var match=NameText.Match(ReadText(candidate),name);
                if(text==0 || match>quality){text=candidate;quality=match;source="player nameplate";}
                if(quality==2)break;
            }
        }
        // 2. Otherwise any scene object named "Nameplate..." whose text is this player's name (how Hank's Improved Spawn finds players).
        if(quality<2)
        {
            var found=FindPlate(name,now);
            if(found!=0){text=found;quality=2;source="nameplate search";}
        }
        if(Unity.IsNull(text))return null;
        anchor.Text=new GameRef(text);anchor.Source=source;anchor.Next=now+ResolveEvery;
        ClassifySpace(anchor,text);
        var line=$"{source}, {(anchor.Space==0?"screen":anchor.Space==1?"camera canvas":"world")} space{(quality<2?", name not matched exactly":"")}";
        if(logged.Add(name+"|"+line))log($"Talking icon for {name}: {line}");
        return anchor;
    }
    void ClassifySpace(Anchor anchor,nint text)
    {
        anchor.Space=2;
        try
        {
            var lookup=Il2Cpp.ClassOf(text).Method("GetComponentInParent","System.Type");
            var canvas=lookup.IsNull?0:lookup.Invoke(text,canvasClass.SystemType);
            if(Unity.IsNull(canvas))return;
            var rootCanvas=Unity.Call(canvas,"get_rootCanvas");if(!Unity.IsNull(rootCanvas))canvas=rootCanvas;
            var mode=Unity.Call<int>(canvas,"get_renderMode");
            if(mode==0)anchor.Space=0;
            else if(mode==1)
            {
                var camera=Unity.Call(canvas,"get_worldCamera");
                if(Unity.IsNull(camera))anchor.Space=0;else{anchor.Space=1;anchor.Camera=new GameRef(camera);}
            }
        }
        catch(Exception e) when (e is Il2CppException or MissingMethodException or InvalidOperationException){}
    }
    nint FindPlate(string name,long now)
    {
        if(now>=nextScan)
        {
            nextScan=now+ScanEvery;
            foreach(var plate in plates)plate.Text.Dispose();
            plates.Clear();
            foreach(var t in FindAll(textClass))
            {
                if(!Unity.Name(SceneRoot(t)).StartsWith("Nameplate",StringComparison.Ordinal))continue;
                var content=ReadText(t);
                if(content.Trim().Length>0)plates.Add((content,new GameRef(t)));
            }
        }
        nint best=0;
        foreach(var (content,text) in plates)
        {
            if(NameText.Match(content,name)!=2 || Unity.IsNull(text.Target))continue;
            if(Unity.Call<bool>(text.Target,"get_isActiveAndEnabled"))return text.Target;
            if(best==0)best=text.Target;
        }
        return best;
    }
    bool Project(Anchor anchor,nint text,nint camera,out Vector3 top,out Vector3 bottom)
    {
        top=bottom=default;
        var transform=Unity.Transform(text);
        Vector3 localTop=default,localBottom=default;
        try
        {
            var bounds=Unity.Call<Bounds>(text,"get_bounds");
            var e=bounds.Extents;
            if(float.IsFinite(e.Y) && e.Y>1e-5f && e.Y<1e5f){var c=bounds.Center;localTop=new(c.X,c.Y+e.Y,c.Z);localBottom=new(c.X,c.Y-e.Y,c.Z);}
        }
        catch(Exception x) when (x is Il2CppException or MissingMethodException or InvalidOperationException){}
        var worldTop=Unity.Call<Vector3>(transform,"TransformPoint",(nint)(&localTop));
        var worldBottom=Unity.Call<Vector3>(transform,"TransformPoint",(nint)(&localBottom));
        if(anchor.Space==0){top=new(worldTop.X,worldTop.Y,1);bottom=new(worldBottom.X,worldBottom.Y,1);return true;}
        var view=anchor.Space==1 && anchor.Camera is not null && !Unity.IsNull(anchor.Camera.Target)?anchor.Camera.Target:camera;
        if(Unity.IsNull(view))return false;
        top=Unity.Call<Vector3>(view,"WorldToScreenPoint",(nint)(&worldTop));
        bottom=Unity.Call<Vector3>(view,"WorldToScreenPoint",(nint)(&worldBottom));
        return true;
    }
    /// <summary>The camera the game is drawing with: Camera.main, else the first active full-screen perspective camera.</summary>
    nint Camera(long now)
    {
        var main=Unity.MainCamera;
        if(!Unity.IsNull(main))return main;
        if(fallbackCamera is not null && !Unity.IsNull(fallbackCamera.Target) && Unity.Call<bool>(fallbackCamera.Target,"get_isActiveAndEnabled"))return fallbackCamera.Target;
        if(now<nextCameraSearch)return 0;
        nextCameraSearch=now+2000;fallbackCamera?.Dispose();fallbackCamera=null;
        var found=Unity.FindObjects(Unity.Class("UnityEngine.Camera")).FirstOrDefault(c=>Unity.Call<bool>(c,"get_isActiveAndEnabled") && !Unity.Call<bool>(c,"get_orthographic") && Unity.IsNull(Unity.Call(c,"get_targetTexture")));
        if(found==0)return 0;
        fallbackCamera=new GameRef(found);return found;
    }
    static string ReadText(nint text){try{return Il2Cpp.ReadString(Unity.Call(text,"get_text"));}catch(Exception e) when (e is Il2CppException or MissingMethodException){return "";}}
    /// <summary>The top of a component's hierarchy, or the "(Clone)" object it was spawned as.</summary>
    static nint SceneRoot(nint component)
    {
        var t=Unity.Transform(component);nint clone=0,root=t;
        for(var depth=0;t!=0 && !Unity.IsNull(t) && depth<64;depth++)
        {
            if(Unity.Name(t).EndsWith("(Clone)",StringComparison.Ordinal))clone=t;
            root=t;t=Unity.Call(t,"get_parent");
        }
        return clone!=0?clone:root;
    }
    static nint[] FindAll(Il2CppClass type)
    {
        var finder=Unity.Class("UnityEngine.Object").Method("FindObjectsByType","System.Type","UnityEngine.FindObjectsInactive","UnityEngine.FindObjectsSortMode");
        if(finder.IsNull)return Unity.FindObjects(type);
        int include=1,sort=0;
        return Il2Cpp.ArrayObjects(finder.Invoke(0,type.SystemType,(nint)(&include),(nint)(&sort)));
    }
    void DropIcons(){foreach(var image in pool)image.Dispose();pool.Clear();overlay?.Dispose();overlay=null;}
    /// <summary>Forget nameplates (scene change); the icons are rebuilt when needed.</summary>
    internal void Reset()
    {
        foreach(var anchor in anchors.Values)anchor.Dispose();anchors.Clear();
        foreach(var plate in plates)plate.Text.Dispose();plates.Clear();
        fallbackCamera?.Dispose();fallbackCamera=null;nextScan=nextCameraSearch=0;
    }
    public void Dispose(){Reset();DropIcons();}
}
