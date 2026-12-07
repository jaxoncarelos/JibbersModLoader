using System.Text.Json.Nodes;
using Jibbers.Sdk;
using Jibbers.Sdk.Interop;
using Jibbers.Sdk.Game.Camera;

namespace JibbersSkyStudio;

public sealed unsafe class SkyStudioMod : JibbersMod
{
    static readonly string[] Presets = ["Map default","Purple Galaxy","Blue Nebula","Milky Way","Crimson Cosmos","Deep Space","Aurora Night","Real Star Map (NASA)","Alpine Blue","Golden Sunrise","Rose Dusk","Winter Overcast","Moonlit Alpine","Emerald Nebula","Solar Ember","Violet Horizon"];
    public override string Id => "skybox_studio";
    public override string Name => "Skybox Studio";
    public override string Author => "Jibbers Mod Studio";
    public override string Description => "Choose from 15 scenic and cosmic panoramic skies, adjust rotation and brightness, or restore the original map sky.";
    public override IEnumerable<Setting> Settings => [
        Setting.Choice("sky", "Sky panorama", Presets, Presets[0]),
        Setting.Slider("rotation", "Rotation", 0, 0, 360, 1),
        Setting.Slider("brightness", "Brightness", 1, .25, 1.5, .05)
    ];

    GameRef? dome, mesh, material, texture, rendererRef; AssetBundles.Bundle? bundle;
    int active = -1, failed = -1, lastFrame = -1, pending = -1, framesSinceApply; long changedAt; nint lastCamera;
    bool unloaded;
    public override void OnLoad()
    {
        Follow.LateUpdateMethod.Around((self, original) => { original(); if (!unloaded && Enabled) Tick(); });
        Jibbers.Sdk.Game.Map.LoadEvent.Subscribe(_ => { Clear(); failed = -1; });
        Log("Sky Studio native settings registered; select a panorama under Options > Mods.");
    }
    public override void OnSettingChanged(string key, JsonNode value)
    {
        if (key is "sky" or "enabled") MainThread.Later(() => { if (unloaded) return; failed = -1; if (!Enabled || GetString("sky") == Presets[0]) Clear(); });
    }
    public override void OnUnload() { unloaded = true; MainThread.Run(() => { try { Clear(); } finally { bundle?.Dispose(); bundle=null; } }); }

    static Il2CppMethod Method(string type, string name, params string[] args)
    {
        var m = Unity.Class(type).Method(name, args);
        if (m.IsNull) throw new MissingMethodException(type, name);
        return m;
    }
    static nint New(string type) { var k = Unity.Class(type); var p = k.New(); k.Method(".ctor", 0).Invoke(p); return p; }
    static void Set<T>(nint obj, string name, T v) where T : unmanaged => Unity.Call(obj, name, (nint)(&v));
    static void Array<T>(nint obj, string setter, Il2CppClass element, T[] values) where T : unmanaged
    {
        using var a = new GameRef(Il2Cpp.NewArray(element, values.Length));
        values.AsSpan().CopyTo(new Span<T>((void*)Il2Cpp.ArrayData(a.Target), values.Length));
        Unity.Call(obj, setter, a.Target);
    }
    static bool Alive(GameRef? r) => r != null && !Unity.IsNull(r.Target);
    static readonly Color[] HorizonColors = [
        new(.7f,.8f,.9f,1),new(.20f,.12f,.36f,1),new(.10f,.20f,.38f,1),new(.18f,.20f,.30f,1),
        new(.32f,.08f,.12f,1),new(.07f,.09f,.16f,1),new(.12f,.24f,.23f,1),new(.10f,.12f,.19f,1),
        new(.62f,.78f,.93f,1),new(.83f,.47f,.24f,1),new(.56f,.29f,.43f,1),new(.63f,.68f,.74f,1),
        new(.10f,.15f,.25f,1),new(.10f,.28f,.20f,1),new(.42f,.20f,.10f,1),new(.24f,.14f,.38f,1)];
    static readonly Type? Coordination = typeof(JibbersMod).Assembly.GetType("Jibbers.Sdk.PanoramaVisuals");
    static readonly Type? StateType = typeof(JibbersMod).Assembly.GetType("Jibbers.Sdk.PanoramaState");
    static readonly System.Reflection.MethodInfo? PublishMethod = Coordination?.GetMethod("Publish");
    int published = -1;
    float publishedBrightness = -1;
    void ReleasePanorama()
    {
        if(published<0)return;
        published=-1; publishedBrightness=-1;
        try { PublishMethod?.Invoke(null,new object?[]{null}); } catch(Exception e) { Log("Optional panorama coordination: "+e.Message); }
    }
    void Publish(int choice)
    {
        if(PublishMethod is null || StateType is null)return;
        var c=HorizonColors[choice]; float b=(float)GetDouble("brightness");
        if(published==choice && publishedBrightness==b)return;
        published=choice;publishedBrightness=b;
        try
        {
            var state=Activator.CreateInstance(StateType,Presets[choice],new Color(c.R*b,c.G*b,c.B*b,1),choice is >=1 and <=7 or >=12 and <=15);
            PublishMethod.Invoke(null,new[]{state});
        }
        catch(Exception e) { Log("Optional panorama coordination: "+e.Message); }
    }
    void Clear()
    {
        ReleasePanorama(); foreach (var r in new[] { dome, mesh, material })
        {
            if (r == null) continue;
            try { if (!Unity.IsNull(r.Target)) Unity.Destroy(r.Target); }
            finally { r.Dispose(); }
        }
        texture?.Dispose(); rendererRef?.Dispose(); rendererRef = null; dome = mesh = material = texture = null; lastCamera = 0;
        active = -1;
    }
    static nint Camera()
    {
        bool Valid(nint c)
        {
            if(Unity.IsNull(c) || !Unity.Call<bool>(c,"get_isActiveAndEnabled") || Unity.Call<bool>(c,"get_orthographic") || !Unity.IsNull(Unity.Call(c,"get_targetTexture")) || Unity.Call<int>(c,"get_cameraType") != 1 || Unity.Call<float>(c,"get_farClipPlane") <= 100) return false;
            var rect=Unity.Call<Rect>(c,"get_rect");
            return rect.Width > .8f && rect.Height > .8f;
        }
        var main = Unity.MainCamera;
        if (Valid(main)) return main;
        return Unity.FindObjects(Unity.Class("UnityEngine.Camera")).Where(Valid).OrderByDescending(c=>Unity.Call<float>(c,"get_farClipPlane")).FirstOrDefault();
    }
    void Tick()
    {
        int choice = System.Array.IndexOf(Presets, GetString("sky"));
        if (choice <= 0) { if (dome != null) Clear(); return; }
        if (failed == choice) return; if (pending != choice) { pending = choice; changedAt = Environment.TickCount64; } if (active != choice && Environment.TickCount64 - changedAt < 250) return;
        try
        {
            int frame = Il2Cpp.Unbox<int>(Unity.CallStatic(Unity.Class("UnityEngine.Time"),"get_frameCount"));
            if(frame == lastFrame) return; lastFrame = frame;
            var cam = Camera();
            if (cam == 0) { ReleasePanorama(); if (Alive(dome)) Set(dome!.Target,"SetActive",false); return; }
            if (choice != active || !Alive(dome)) { Clear(); Create(choice); }
            Position(cam); Publish(choice);
            if (lastCamera != cam)
            {
                lastCamera=cam; framesSinceApply=0;
                Log($"Sky camera: {Unity.Name(cam)} far={Unity.Call<float>(cam,"get_farClipPlane")} mask=0x{Unity.Call<int>(cam,"get_cullingMask"):X8} clear={Unity.Call<int>(cam,"get_clearFlags")}; queue={Unity.Call<int>(material!.Target,"get_renderQueue")}");
            }
            if (++framesSinceApply == 30 && Alive(rendererRef))
            {
                var bounds=Unity.Call<Bounds>(rendererRef!.Target,"get_bounds");
                Log($"Sky visibility: {Unity.Call<bool>(rendererRef.Target,"get_isVisible")} center={bounds.Center} extents={bounds.Extents} camera={Unity.Position(cam)}");
            }
        }
        catch(Exception e) { failed = choice; try { Clear(); } catch {} Log("Sky restored to map default: " + e.Message); }
    }
    void Create(int choice)
    {
        var shader = Method("UnityEngine.Shader","Find","System.String").Invoke(0, Il2Cpp.String("Universal Render Pipeline/Unlit"));
        if (Unity.IsNull(shader) || !Unity.Call<bool>(shader,"get_isSupported")) throw new NotSupportedException("URP unlit shader unavailable.");
        bundle ??= AssetBundles.Load(Path.Combine(Bootstrap.GameDir,"JibbersMods","packages","jibbers_skybox_studio","skyboxstudio.bundle"));
        var asset=bundle.LoadAsset("sky_"+choice,Unity.Class("UnityEngine.Texture2D"));
        if(Unity.IsNull(asset))throw new InvalidDataException("Panorama asset missing.");
        texture=new GameRef(asset);
        Il2CppClass k;
        int w=Unity.Call<int>(texture.Target,"get_width"), h=Unity.Call<int>(texture.Target,"get_height");
        if (w>4096 || w!=h*2) throw new InvalidDataException("Panorama dimensions invalid.");
        // Texture wrap and filtering are set at asset import.
        k=Unity.Class("UnityEngine.Material"); material=new GameRef(k.New()); k.Method(".ctor","UnityEngine.Shader").Invoke(material.Target,shader);
        Method("UnityEngine.Material","SetTexture","System.String","UnityEngine.Texture").Invoke(material.Target,Il2Cpp.String("_BaseMap"),texture.Target);
        float cull=0,zwrite=0;
        var sf=Method("UnityEngine.Material","SetFloat","System.String","System.Single");
        sf.Invoke(material.Target,Il2Cpp.String("_Cull"),(nint)(&cull)); sf.Invoke(material.Target,Il2Cpp.String("_ZWrite"),(nint)(&zwrite));
        // The retail environment uses a custom sky render pass. Draw the panorama in the
        // transparent phase after the background, but keep the default depth test so terrain occludes it.
        Set(material.Target,"set_renderQueue",2999);
        mesh=new GameRef(New("UnityEngine.Mesh"));
        const int nx=96,ny=48; var v=new Vector3[(nx+1)*(ny+1)]; var uv=new Vector2[v.Length]; var t=new int[nx*ny*6]; int ix=0;
        for(int y=0;y<=ny;y++){float a=MathF.PI*y/ny,r=MathF.Sin(a);for(int x=0;x<=nx;x++){float b=2*MathF.PI*x/nx;int i=y*(nx+1)+x;v[i]=new(r*MathF.Cos(b),MathF.Cos(a),r*MathF.Sin(b));uv[i]=new((float)x/nx,1f-(float)y/ny);if(y<ny&&x<nx){int j=i+nx+1;t[ix++]=i;t[ix++]=j;t[ix++]=i+1;t[ix++]=i+1;t[ix++]=j;t[ix++]=j+1;}}}
        Array(mesh.Target,"set_vertices",Unity.Class("UnityEngine.Vector3"),v);
        Array(mesh.Target,"set_uv",Unity.Class("UnityEngine.Vector2"),uv);
        Array(mesh.Target,"set_triangles",Il2Cpp.RequireClass("mscorlib.dll","System.Int32"),t);
        Unity.Call(mesh.Target,"RecalculateBounds");
        k=Unity.Class("UnityEngine.GameObject"); dome=new GameRef(k.New()); k.Method(".ctor","System.String").Invoke(dome.Target,Il2Cpp.String("Mod Studio custom sky"));
        Set(dome.Target,"SetActive",false);
        var add=k.Method("AddComponent","System.Type");
        var filter=add.Invoke(dome.Target,Unity.Class("UnityEngine.MeshFilter").SystemType);
        Unity.Call(filter,"set_sharedMesh",mesh.Target);
        var renderer=add.Invoke(dome.Target,Unity.Class("UnityEngine.MeshRenderer").SystemType); rendererRef=new GameRef(renderer);
        Unity.Call(renderer,"set_sharedMaterial",material.Target);
        Set(renderer,"set_shadowCastingMode",0); Set(renderer,"set_receiveShadows",false); Set(renderer,"set_lightProbeUsage",0); Set(renderer,"set_reflectionProbeUsage",0);
        active=choice; lastCamera=0; framesSinceApply=0; Log($"Sky prepared: {Presets[choice]} ({w}x{h}), late background draw.");
    }
    void Position(nint cam)
    {
        int mask=Unity.Call<int>(cam,"get_cullingMask"), layer=0;
        while(layer<32 && (mask & (1<<layer))==0) layer++;
        float far=Unity.Call<float>(cam,"get_farClipPlane");
        if(layer==32 || !float.IsFinite(far)){Set(dome!.Target,"SetActive",false);return;}
        Set(dome!.Target,"set_layer",layer);
        nint tr=Unity.Transform(dome.Target); Set(tr,"set_position",Unity.Position(cam));
        float rad=(float)GetDouble("rotation")*MathF.PI/360;
        Set(tr,"set_rotation",new Quaternion(0,MathF.Sin(rad),0,MathF.Cos(rad)));
        float radius=far*.92f; Set(tr,"set_localScale",new Vector3(radius,radius,radius));
        float b=(float)GetDouble("brightness"); var col=new Color(b,b,b,1);
        Method("UnityEngine.Material","SetColor","System.String","UnityEngine.Color").Invoke(material!.Target,Il2Cpp.String("_BaseColor"),(nint)(&col));
        Set(dome.Target,"SetActive",true);
    }
}
