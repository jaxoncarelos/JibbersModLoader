using Jibbers.Sdk;
using Jibbers.Sdk.Interop;

namespace SlopeVoice;
internal enum MicState {Idle,Speaking,Muted}
/// <summary>The microphone icon sheet (one texture; each state is a region of it).</summary>
internal sealed unsafe class MicIcons : IDisposable
{
    GameRef? texture;
    internal nint Texture()
    {
        if(texture is not null && !Unity.IsNull(texture.Target))return texture.Target;
        texture?.Dispose();var type=Unity.Class("UnityEngine.Texture2D");var value=type.New();
        using var hold=new GameRef(value);int width=2,height=2,format=4;byte mips=0;
        type.Method(".ctor","System.Int32","System.Int32","UnityEngine.TextureFormat","System.Boolean").Invoke(value,(nint)(&width),(nint)(&height),(nint)(&format),(nint)(&mips));
        var png=IconAssets.Microphones();
        using var array=new GameRef(Il2Cpp.NewArray(Il2Cpp.RequireClass("mscorlib.dll","System.Byte"),png.Length));
        png.CopyTo(new Span<byte>((void*)Il2Cpp.ArrayData(array.Target),png.Length));
        var decoder=Unity.Class("UnityEngine.ImageConversion").Method("LoadImage","UnityEngine.Texture2D","System.Byte[]","System.Boolean");
        byte discardCpuCopy=1;
        if(!decoder.Invoke<bool>(0,value,array.Target,(nint)(&discardCpuCopy)))throw new InvalidOperationException("Cannot load microphone icon PNG");
        UnityProperties.Set(value,"set_filterMode",1);UnityProperties.Set(value,"set_wrapMode",1);
        texture=new GameRef(value);return value;
    }
    public void Dispose(){if(texture is not null){if(!Unity.IsNull(texture.Target))Unity.Destroy(texture.Target);texture.Dispose();texture=null;}}
}
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
internal readonly record struct TextureRegion(float X,float Y,float Width,float Height);
/// <summary>
/// One microphone image. Without a parent it is your own bottom-left mic on its own canvas; with a
/// parent (a <see cref="PlayerIconOverlay"/>) it is a talking icon placed by screen position.
/// </summary>
internal sealed unsafe class MicImage : IDisposable
{
    readonly OwnedGameObject root;readonly GameRef image;readonly MicIcons icons;MicState? last;float lastHeight=-1;bool? lastVisible;nint lastTexture;
    internal bool Dead=>Unity.IsNull(root.Target) || Unity.IsNull(image.Target);
    internal MicImage(MicIcons icons,nint parent=0)
    {
        this.icons=icons;root=OwnedGameObject.Create(parent==0?"EasyVoiceChat.Microphone":"EasyVoiceChat.TalkingIcon");
        try
        {
            if(parent==0)
            {
                var canvas=root.AddComponent("UnityEngine.Canvas");UnityProperties.Set(canvas,"set_renderMode",0);UnityProperties.Set(canvas,"set_sortingOrder",925);
                var scaler=root.AddComponent("UnityEngine.UI.CanvasScaler");UnityProperties.Set(scaler,"set_uiScaleMode",1);UnityProperties.Set(scaler,"set_referenceResolution",new Vector2(1920,1080));UnityProperties.Set(scaler,"set_matchWidthOrHeight",0.5f);
                using var child=OwnedGameObject.Create("Icon");var raw=child.AddComponent("UnityEngine.UI.RawImage");image=new GameRef(raw);child.AttachTo(root.Transform);
            }
            else
            {
                image=new GameRef(root.AddComponent("UnityEngine.UI.RawImage"));root.AttachTo(parent);
            }
            UnityProperties.Set(image.Target,"set_raycastTarget",false);
            var rect=Unity.Call(image.Target,"get_rectTransform");var anchor=new Vector2(0,0);
            UnityProperties.Set(rect,"set_anchorMin",anchor);UnityProperties.Set(rect,"set_anchorMax",anchor);UnityProperties.Set(rect,"set_pivot",new Vector2(0.5f,0.5f));
            UnityProperties.Set(rect,"set_sizeDelta",new Vector2(56,56));
            UnityProperties.Set(rect,"set_anchoredPosition",parent==0?new Vector2(MicLayout.IconX,MicLayout.IconY):new Vector2(0,0));
            UnityProperties.Set(rect,"set_localScale",new Vector3(1,1,1));
        }
        catch{root.Dispose();throw;}
    }
    /// <param name="height">Icon height in 1920x1080 canvas units.</param>
    internal void Show(MicState state,bool visible,float height=56)
    {
        if(Dead)return;
        if(visible)
        {
            var texture=icons.Texture();
            if(last!=state || texture!=lastTexture || Math.Abs(height-lastHeight)>0.5f)
            {
                Unity.Call(image.Target,"set_texture",texture);
                var region=IconAssets.Region(state);
                UnityProperties.Set(image.Target,"set_uvRect",new TextureRegion(region.X,region.Y,region.Width,region.Height));
                UnityProperties.Set(Unity.Call(image.Target,"get_rectTransform"),"set_sizeDelta",new Vector2(height*region.Aspect,height));
                last=state;lastHeight=height;lastTexture=texture;
            }
        }
        if(lastVisible!=visible){UnityProperties.Set(root.Target,"SetActive",visible);lastVisible=visible;}
    }
    /// <summary>Centres the icon on a screen point given as a fraction of the screen (0-1, origin bottom-left).</summary>
    internal void Place(Vector2 screenFraction)
    {
        var rect=Unity.Call(image.Target,"get_rectTransform");
        UnityProperties.Set(rect,"set_anchorMin",screenFraction);UnityProperties.Set(rect,"set_anchorMax",screenFraction);
    }
    public void Dispose(){image.Dispose();root.Dispose();}
}
/// <summary>The screen-space canvas holding the talking icons, just below your own mic.</summary>
internal sealed class PlayerIconOverlay : IDisposable
{
    readonly OwnedGameObject root;
    internal nint Transform=>root.Transform;
    internal bool Dead=>Unity.IsNull(root.Target);
    internal PlayerIconOverlay()
    {
        root=OwnedGameObject.Create("EasyVoiceChat.TalkingIcons");
        try
        {
            var canvas=root.AddComponent("UnityEngine.Canvas");UnityProperties.Set(canvas,"set_renderMode",0);UnityProperties.Set(canvas,"set_sortingOrder",924);
            var scaler=root.AddComponent("UnityEngine.UI.CanvasScaler");UnityProperties.Set(scaler,"set_uiScaleMode",1);UnityProperties.Set(scaler,"set_referenceResolution",new Vector2(1920,1080));UnityProperties.Set(scaler,"set_matchWidthOrHeight",0.5f);
        }
        catch{root.Dispose();throw;}
    }
    public void Dispose()=>root.Dispose();
}
/// <summary>Where a talking icon goes, from the name text's top and bottom on screen. Pure maths, testable.</summary>
internal static class MarkerPlacement
{
    /// <summary>The CanvasScaler factor for a 1920x1080 reference matched half-way between width and height.</summary>
    internal static float CanvasScale(int width,int height)=>width<=0 || height<=0?1:(float)(Math.Sqrt(width/1920.0)*Math.Sqrt(height/1080.0));
    /// <param name="top">Top centre of the name text in screen pixels (origin bottom-left, Z = depth in front of the camera).</param>
    /// <param name="bottom">Bottom centre of the name text, the same way (equal to top when the text size is unknown).</param>
    /// <param name="anchor">Icon centre as a fraction of the screen.</param>
    /// <param name="size">Icon height in canvas units.</param>
    internal static bool TryPlace(Vector3 top,Vector3 bottom,int width,int height,float scale,out Vector2 anchor,out float size)
    {
        anchor=default;size=0;
        if(width<=0 || height<=0 || !(scale>0) || !Finite(top) || !Finite(bottom) || top.Z<=0.05f || bottom.Z<=0.05f)return false;
        var textPixels=Math.Abs(top.Y-bottom.Y);
        var known=textPixels>=2;
        size=known?Math.Clamp(textPixels/scale*1.5f,22,46):30;
        var x=(top.X+bottom.X)/2;
        var y=Math.Max(top.Y,bottom.Y)+(known?4:18)*scale+size*scale/2;
        var margin=size*scale;
        if(x<-margin || x>width+margin || y<-margin || y>height+margin)return false;
        anchor=new(x/width,y/height);return true;
    }
    static bool Finite(Vector3 v)=>float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
internal static class NameText
{
    /// <summary>A player name as the game might print it: rich-text tags removed, trimmed, case-folded.</summary>
    internal static string Normalize(string text)=>System.Text.RegularExpressions.Regex.Replace(text??"","<[^>]*>","").Trim().ToLowerInvariant();
    /// <summary>2 = the text is exactly the name, 1 = it contains the name, 0 = neither.</summary>
    internal static int Match(string text,string name)
    {
        var t=Normalize(text);var n=Normalize(name);
        if(n.Length==0 || t.Length==0)return 0;
        return t==n?2:n.Length>=3 && t.Contains(n,StringComparison.Ordinal)?1:0;
    }
}

/// <summary>Bottom-left voice HUD layout (1920x1080 canvas units). Sits above the game's own bottom-left panel (spawn point, speed), which reaches about 124 units up.</summary>
internal static class MicLayout
{
    internal const float IconX=56,IconY=170,IconHeight=56;
    internal static Vector2 Status=>new(IconX+28,IconY-20);          // 40-unit-tall line, vertically centred on the mic
    internal static Vector2 TalkerList=>new(34,IconY+IconHeight/2+10); // grows upward from just above the mic
}

/// <summary>Which player you mean when you press the mute-player key: the nameplate nearest the screen centre.</summary>
internal static class AimPick
{
    /// <summary>Within this fraction of the screen height from the centre (about 130 px at 1080p).</summary>
    internal const float Radius=0.12f;
    /// <summary>The id whose screen point (pixels, z = depth) is nearest the centre and within <paramref name="radius"/>; -1 if none.</summary>
    internal static int Closest(IEnumerable<(int Id,Vector3 Screen)> points,float width,float height,float radius=Radius)
    {
        var best=-1;var bestDistance=float.MaxValue;
        if(!(width>0) || !(height>0))return best;
        foreach(var (id,p) in points)
        {
            if(!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z) || p.Z<=0.05f)continue;
            float dx=p.X-width/2,dy=p.Y-height/2;
            var distance=MathF.Sqrt(dx*dx+dy*dy)/height;
            if(distance<=radius && distance<bestDistance){best=id;bestDistance=distance;}
        }
        return best;
    }
}
