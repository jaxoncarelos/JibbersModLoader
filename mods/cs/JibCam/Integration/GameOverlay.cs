using Jibbers.Sdk;
using Jibbers.Sdk.Interop;
using Jibbers.Sdk.Symbols;
using JibCam.Qr;

namespace JibCam.Integration;

/// <summary>What the overlay shows this frame.</summary>
/// <param name="Url">The phone link, as a QR code.</param>
/// <param name="Tag">The tag's text ("Jib Cam", "REC 0:12").</param>
internal readonly record struct OverlayState(string Url, string Tag);

/// <summary>
/// Jib Cam's corner of the screen (top left), drawn by the game's own UI: the mod clones the
/// game's KM/H chip and one of its replay-control labels, so they keep the game's graphic, its
/// UIStyled component (role, theme, font, outline, tilt) and layout. It only changes their text.
/// A chip clone restyled as a cream chip frames the QR code. Until the game's HUD is found (or on a build that changes it), it uses
/// plain UI. Main thread only.
/// </summary>
internal sealed unsafe class GameOverlay : IDisposable
{
    const float Margin = 28, PanelSize = 125, Pad = 6, Gap = 10;

    readonly Action<string> log;
    OwnedGameObject? canvas, holder;
    GameRef? panel, qrImage, tag, tagText, tagBack, tagBackText, caption;
    GameRef? qrTexture;
    string qrFor = "", shownTag = "";
    bool styledByGame;
    DateTime nextSearch;
    float tagHeight = 44;

    public GameOverlay(Action<string> log) => this.log = log;

    static bool Alive(GameRef? r) => r is not null && !Unity.IsNull(r.Target);
    static nint Go(nint component) => Unity.Call(component, "get_gameObject");
    static nint Rect(nint component) => Unity.Call(component, "get_transform");

    // ---- finding the game's own pieces ----

    static string Text(nint tmp)
    {
        try { return Il2Cpp.ReadString(Unity.Call(tmp, "get_text")) ?? ""; }
        catch (Il2CppException) { return ""; }
    }

    /// <summary>The game's KM/H chip (the nearest parent of the "KM/H" text that draws a graphic) and a replay-control label's text.</summary>
    static (nint Chip, nint ChipText, nint Label) FindTemplates()
    {
        nint chip = 0, chipText = 0, label = 0;
        var graphic = Unity.Class("UnityEngine.UI.Graphic");
        foreach (var t in Unity.FindObjects(Unity.Class("TMPro.TMP_Text")))
        {
            if (Unity.IsNull(t)) continue;
            var s = Text(t).Trim();
            if (chip == 0 && s.Equals("KM/H", StringComparison.OrdinalIgnoreCase))
            {
                chipText = t;
                chip = Go(t);
                // Up to three parents: the first that draws something (the chip's fill).
                var tr = Rect(t);
                for (var i = 0; i < 3; i++)
                {
                    tr = Unity.Call(tr, "get_parent");
                    if (tr == 0 || Unity.IsNull(tr)) break;
                    var g = Unity.GetComponent(tr, graphic);
                    if (g != 0 && !Unity.IsNull(g)) { chip = Go(tr); break; }
                }
            }
            if (label == 0 && (s.StartsWith("Move Cam", StringComparison.OrdinalIgnoreCase) || s.StartsWith("Rotate Cam", StringComparison.OrdinalIgnoreCase)))
                label = Go(t);
        }
        return (chip, chipText, label);
    }

    /// <summary>Components a clone may keep: Unity UI, TextMeshPro, layout, the game's UI styling. Anything else (a game script) is removed before the clone wakes.</summary>
    static bool Keep(nint component)
    {
        var k = Il2Cpp.ClassOf(component);
        var ns = k.Namespace;
        return ns.StartsWith("UnityEngine") || ns.StartsWith("TMPro") || ns.StartsWith("MPUIKIT") || k.Name is "UIStyled";
    }

    /// <summary>A copy of a game UI object under <paramref name="parent"/>: made under an inactive holder so none of its scripts run, stripped to UI parts, then moved in.</summary>
    nint Clone(nint template, nint parent)
    {
        var instantiate = Unity.Class("UnityEngine.Object").Method("Instantiate", "UnityEngine.Object", "UnityEngine.Transform");
        if (instantiate.IsNull) throw new InvalidOperationException("Object.Instantiate(Object, Transform) is missing");
        var copy = instantiate.Invoke(0, template, holder!.Transform);
        var destroyNow = Unity.Class("UnityEngine.Object").Method("DestroyImmediate", "UnityEngine.Object");
        foreach (var c in Unity.GetComponentsInChildren(copy, Unity.Class("UnityEngine.Component"), includeInactive: true))
        {
            if (Unity.IsNull(c) || Keep(c)) continue;
            log($"overlay: left out {Il2Cpp.ClassOf(c).FullName} from the copy of {Unity.Name(template)}");
            destroyNow.Invoke(0, c);
        }
        var tr = Unity.Transform(copy);
        var no = (byte)0;
        Unity.Call(tr, "SetParent", parent, (nint)(&no));
        UnityProperties.Set(copy, "SetActive", true);
        return copy;
    }

    static void RemoveLayout(nint go)
    {
        var destroyNow = Unity.Class("UnityEngine.Object").Method("DestroyImmediate", "UnityEngine.Object");
        foreach (var name in new[] { "UnityEngine.UI.ContentSizeFitter", "UnityEngine.UI.HorizontalLayoutGroup", "UnityEngine.UI.VerticalLayoutGroup", "UnityEngine.UI.LayoutElement" })
            foreach (var c in Unity.GetComponentsInChildren(go, Unity.Class(name), includeInactive: true))
                if (!Unity.IsNull(c)) destroyNow.Invoke(0, c);
    }

    /// <summary>Gives a cloned chip another of the game's styles (by its UIRole name) and lets the game restyle it.</summary>
    void Restyle(nint go, string role)
    {
        try
        {
            var styledClass = Il2Cpp.RequireClass("Assembly-CSharp.dll", "UIStyled");
            var styled = Unity.GetComponent(go, styledClass);
            if (styled == 0 || Unity.IsNull(styled)) return;
            var roleClass = Il2Cpp.RequireClass("Assembly-CSharp.dll", "UIRole");
            var value = roleClass.Field(role).Get<int>(0);
            styledClass.Field("role").Set(styled, value);
            var apply = styledClass.Method("Apply", 1);
            var instant = (byte)1;
            if (!apply.IsNull) apply.Invoke(styled, (nint)(&instant));
        }
        catch (Exception e) when (e is Il2CppException or InvalidOperationException or MissingMethodException or MissingMemberException or SymbolException)
        {
            log($"overlay: couldn't restyle as {role}: {e.Message}");
        }
    }

    static nint FirstText(nint go)
    {
        var texts = Unity.GetComponentsInChildren(go, Unity.Class("TMPro.TMP_Text"), includeInactive: true);
        return texts.FirstOrDefault(t => !Unity.IsNull(t));
    }

    static void Place(nint go, float x, float y, float? w = null, float? h = null)
    {
        var t = Unity.Transform(go);
        UnityProperties.Set(t, "set_anchorMin", new Vector2(0, 1));
        UnityProperties.Set(t, "set_anchorMax", new Vector2(0, 1));
        UnityProperties.Set(t, "set_pivot", new Vector2(0, 1));
        UnityProperties.Set(t, "set_anchoredPosition", new Vector2(x, -y));
        if (w is { } ww && h is { } hh) UnityProperties.Set(t, "set_sizeDelta", new Vector2(ww, hh));
    }

    static void SetText(GameRef? t, string text)
    {
        if (Alive(t)) Unity.Call(t!.Target, "set_text", Il2Cpp.String(text));
    }

    // ---- building ----

    bool Build()
    {
        var built = canvas is not null && !Unity.IsNull(canvas.Target) && Alive(panel) && Alive(tag);
        // Built from the game's HUD: done. Built plain: look for the game's HUD again once a second.
        if (built && (styledByGame || DateTime.UtcNow < nextSearch)) return true;
        var (chip, chipText, label) = FindTemplates();
        if (chip == 0)
        {
            nextSearch = DateTime.UtcNow.AddSeconds(1);
            if (built) return true;
        }
        Dispose();
        canvas = OwnedGameObject.Create("Mod_JibCam_Overlay");
        Unity.CallStatic(Unity.Class("UnityEngine.Object"), "DontDestroyOnLoad", canvas.Target);
        var c = canvas.AddComponent("UnityEngine.Canvas");
        UnityProperties.Set(c, "set_renderMode", 0); // ScreenSpaceOverlay
        UnityProperties.Set(c, "set_sortingOrder", 900);
        var scaler = canvas.AddComponent("UnityEngine.UI.CanvasScaler");
        UnityProperties.Set(scaler, "set_uiScaleMode", 1); // ScaleWithScreenSize
        UnityProperties.Set(scaler, "set_referenceResolution", new Vector2(1920, 1080));
        UnityProperties.Set(scaler, "set_matchWidthOrHeight", 0.5f);
        holder = OwnedGameObject.Create("Mod_JibCam_Holder");
        UnityProperties.Set(holder.Target, "SetActive", false);
        Unity.CallStatic(Unity.Class("UnityEngine.Object"), "DontDestroyOnLoad", holder.Target);

        styledByGame = false;
        if (chip != 0)
        {
            try
            {
                // The tag: the game's KM/H chip with our text, as two copies on top of each other: the
                // back one shows only its dark border, the front one only its orange and text, so the
                // orange is always in front of the border (and both keep the same layout).
                Describe(chip);
                (tagBack, tagBackText) = TagLayer(chip, front: false);
                (tag, tagText) = TagLayer(chip, front: true);
                var size = Unity.Call<Vector2>(Unity.Transform(chip), "get_sizeDelta");
                if (size.Y > 10) tagHeight = size.Y;
                // The frame for the QR code / picture: another chip, restyled cream, emptied, sized by us.
                var p = Clone(chip, canvas.Transform);
                RemoveLayout(p);
                foreach (var text in Unity.GetComponentsInChildren(p, Unity.Class("TMPro.TMP_Text"), includeInactive: true))
                    if (!Unity.IsNull(text)) UnityProperties.Set(Go(text), "SetActive", false);
                Restyle(p, "HudChipCream");
                panel = new GameRef(p);
                if (label != 0)
                {
                    var l = Clone(label, canvas.Transform);
                    foreach (var child in Unity.GetComponentsInChildren(l, Unity.Class("UnityEngine.UI.Graphic"), includeInactive: true))
                        if (!Unity.IsNull(child) && Go(child) != l) UnityProperties.Set(Go(child), "SetActive", false); // its button icon
                    caption = new GameRef(FirstText(l));
                }
                // The tag in front of the QR code's frame: drawn last.
                Unity.Call(Unity.Transform(tagBack!.Target), "SetAsLastSibling");
                Unity.Call(Unity.Transform(tag!.Target), "SetAsLastSibling");
                styledByGame = true;
                log($"overlay: drawn with the game's own HUD pieces ({Unity.Name(chip)}{(label != 0 ? $", {Unity.Name(label)}" : "")})");
            }
            catch (Exception e) when (e is Il2CppException or InvalidOperationException or MissingMethodException or MissingMemberException or SymbolException)
            {
                log($"overlay: couldn't copy the game's HUD ({e.Message}): plain look");
                Cleanup.Run(() => tag?.Dispose(), () => panel?.Dispose(), () => caption?.Dispose(), () => tagText?.Dispose(), () => tagBack?.Dispose(), () => tagBackText?.Dispose());
                tag = panel = caption = tagText = tagBack = tagBackText = null;
                styledByGame = false;
            }
        }
        if (!styledByGame) BuildPlain(chipText);

        // The QR code sits inside the frame.
        qrImage = new GameRef(Child(panel!.Target, "QR"));
        qrFor = shownTag = "";
        return true;
    }

    static bool Dark(Color c) => 0.2126f * c.R + 0.7152f * c.G + 0.0722f * c.B < 0.3f;

    /// <summary>One copy of the game's chip as a tag: our text where "KM/H" was; the front copy hides dark parts, the back copy everything else.</summary>
    (GameRef Root, GameRef? Text) TagLayer(nint chip, bool front)
    {
        var t = Clone(chip, canvas!.Transform);
        nint mine = 0;
        foreach (var text in Unity.GetComponentsInChildren(t, Unity.Class("TMPro.TMP_Text"), includeInactive: true))
        {
            if (Unity.IsNull(text)) continue;
            if (mine == 0 && Text(text).Trim().Equals("KM/H", StringComparison.OrdinalIgnoreCase)) mine = text;
            else UnityProperties.Set(Go(text), "SetActive", false); // the speed
        }
        if (mine == 0) mine = FirstText(t);
        if (mine != 0) UnityProperties.Set(Go(mine), "SetActive", true);
        var tmp = Unity.Class("TMPro.TMP_Text");
        foreach (var g in Unity.GetComponentsInChildren(t, Unity.Class("UnityEngine.UI.Graphic"), includeInactive: true))
        {
            if (Unity.IsNull(g)) continue;
            var isText = tmp.IsAssignableFrom(Il2Cpp.ClassOf(g));
            var show = isText ? front : front != Dark(Unity.Call<Color>(g, "get_color"));
            // CanvasRenderer alpha: the game's styling (which sets colours) leaves it alone.
            var zero = 0f;
            if (!show) Unity.Call(Unity.Call(g, "get_canvasRenderer"), "SetAlpha", (nint)(&zero));
        }
        return (new GameRef(t), mine != 0 ? new GameRef(mine) : null);
    }

    /// <summary>Writes the chip's parts to the log (what draws what, in which order), to check the copy against the game's.</summary>
    void Describe(nint chip)
    {
        var parts = new List<string>();
        var graphic = Unity.Class("UnityEngine.UI.Graphic");
        foreach (var c in Unity.GetComponentsInChildren(chip, Unity.Class("UnityEngine.Component"), includeInactive: true))
        {
            if (Unity.IsNull(c)) continue;
            var k = Il2Cpp.ClassOf(c);
            if (k.Name is "RectTransform" or "CanvasRenderer") continue;
            var what = $"{Unity.Name(Go(c))}:{k.Name}";
            if (graphic.IsAssignableFrom(k))
            {
                var col = Unity.Call<Color>(c, "get_color");
                what += $"({col.R:0.00},{col.G:0.00},{col.B:0.00},{col.A:0.00})";
            }
            parts.Add(what);
        }
        log("overlay: the KM/H chip is " + string.Join(" | ", parts));
    }

    static nint Child(nint parent, string name)
    {
        using var go = OwnedGameObject.Create(name);
        var raw = go.AddComponent("UnityEngine.UI.RawImage");
        UnityProperties.Set(raw, "set_raycastTarget", false);
        var t = Unity.Call(raw, "get_rectTransform");
        // Fills the frame, inset by the padding.
        UnityProperties.Set(t, "set_anchorMin", new Vector2(0, 0));
        UnityProperties.Set(t, "set_anchorMax", new Vector2(1, 1));
        UnityProperties.Set(t, "set_offsetMin", new Vector2(Pad, Pad));
        UnityProperties.Set(t, "set_offsetMax", new Vector2(-Pad, -Pad));
        go.AttachTo(Unity.Transform(parent));
        return raw;
    }

    /// <summary>Without the game's chip: a cream panel and orange tag in plain UI, text in a game font.</summary>
    void BuildPlain(nint gameText)
    {
        nint Box(string name, Color color)
        {
            using var go = OwnedGameObject.Create(name);
            var img = go.AddComponent("UnityEngine.UI.Image");
            UnityProperties.Set(img, "set_color", color);
            UnityProperties.Set(img, "set_raycastTarget", false);
            go.AttachTo(canvas!.Transform);
            return Go(img);
        }
        panel = new GameRef(Box("Panel", new Color(0.99f, 0.96f, 0.89f, 1)));
        var t = Box("Tag", new Color(1, 154 / 255f, 28 / 255f, 1));
        tag = new GameRef(t);
        tagHeight = 44;
        using var label = OwnedGameObject.Create("Text");
        var tmp = label.AddComponent("TMPro.TextMeshProUGUI");
        var font = gameText != 0 ? Unity.Call(gameText, "get_font")
            : Unity.FindObjects(Unity.Class("TMPro.TMP_Text")).Select(x => Unity.Call(x, "get_font")).FirstOrDefault(f => f != 0 && !Unity.IsNull(f));
        if (font != 0) Unity.Call(tmp, "set_font", font);
        UnityProperties.Set(tmp, "set_fontSize", 26f);
        UnityProperties.Set(tmp, "set_color", new Color(13 / 255f, 13 / 255f, 22 / 255f, 1));
        UnityProperties.Set(tmp, "set_alignment", Unity.Class("TMPro.TextAlignmentOptions").Field("Center").Get<int>(0));
        UnityProperties.Set(tmp, "set_raycastTarget", false);
        var rt = Unity.Call(tmp, "get_rectTransform");
        UnityProperties.Set(rt, "set_anchorMin", new Vector2(0, 0));
        UnityProperties.Set(rt, "set_anchorMax", new Vector2(1, 1));
        UnityProperties.Set(rt, "set_offsetMin", new Vector2(0, 0));
        UnityProperties.Set(rt, "set_offsetMax", new Vector2(0, 0));
        label.AttachTo(Unity.Transform(t));
        tagText = new GameRef(tmp);
        Place(t, Margin, Margin, 200, tagHeight);
        log("overlay: the game's KM/H chip isn't on screen yet: plain look until it is");
    }

    // ---- every frame ----

    public void Show(OverlayState s)
    {
        if (!Build()) return;
        UnityProperties.Set(canvas!.Target, "SetActive", true);
        if (s.Url.Length > 0 && s.Url != qrFor) { UploadQr(s.Url); qrFor = s.Url; }
        Place(panel!.Target, Margin, Margin, PanelSize, PanelSize);
        var tagY = Margin + PanelSize + Gap;
        Place(tag!.Target, Margin, tagY);
        if (Alive(tagBack)) Place(tagBack!.Target, Margin, tagY);
        if (s.Tag != shownTag)
        {
            SetText(tagText, s.Tag);
            SetText(tagBackText, s.Tag);
            shownTag = s.Tag;
        }
        if (Alive(caption))
        {
            SetText(caption, "Scan to film");
            Place(Go(caption!.Target), Margin, tagY + tagHeight + 6);
        }
    }

    public void Hide()
    {
        if (canvas is not null && !Unity.IsNull(canvas.Target)) UnityProperties.Set(canvas.Target, "SetActive", false);
    }

    void UploadQr(string url)
    {
        const int px = 512;
        // Joined modules in deep purple on transparent: the cream frame is the code's quiet zone.
        var rgba = QrArt.DrawJoined(QrCode.EncodeCompact(url, out _), px, margin: 0.6f, ink: (0x2e, 0x22, 0x40));
        var flipped = new byte[rgba.Length];
        var row = px * 4;
        for (var y = 0; y < px; y++) Buffer.BlockCopy(rgba, y * row, flipped, (px - 1 - y) * row, row); // Unity's rows run bottom-up
        var tk = Unity.Class("UnityEngine.Texture2D");
        if (!Alive(qrTexture))
        {
            qrTexture?.Dispose();
            var tex = tk.New();
            int w = px, h = px, format = 4; // RGBA32
            var mips = (byte)0;
            tk.Method(".ctor", "System.Int32", "System.Int32", "UnityEngine.TextureFormat", "System.Boolean").Invoke(tex, (nint)(&w), (nint)(&h), (nint)(&format), (nint)(&mips));
            UnityProperties.Set(tex, "set_filterMode", 1); // Bilinear
            qrTexture = new GameRef(tex);
        }
        Fill(tk, qrTexture!.Target, flipped);
        Unity.Call(qrTexture.Target, "Apply");
        Unity.Call(qrImage!.Target, "set_texture", qrTexture.Target);
    }

    /// <summary>Puts RGBA bytes into a Texture2D with whichever method this game build kept (as the loader repo's Phone Camera mod does).</summary>
    static void Fill(Il2CppClass tk, nint tex, byte[] rgba)
    {
        var raw = tk.Method("LoadRawTextureData", "System.IntPtr", "System.Int32");
        if (!raw.IsNull)
        {
            fixed (byte* p = rgba)
            {
                nint ptr = (nint)p;
                var len = rgba.Length;
                raw.Invoke(tex, (nint)(&ptr), (nint)(&len));
            }
            return;
        }
        var bytes = tk.Method("LoadRawTextureData", "System.Byte[]");
        var colors = tk.Method("SetPixels32", "UnityEngine.Color32[]");
        var (method, element) = !bytes.IsNull ? (bytes, Il2Cpp.RequireClass("mscorlib.dll", "System.Byte")) : !colors.IsNull ? (colors, Unity.Class("UnityEngine.Color32")) : default;
        if (method.IsNull) throw new InvalidOperationException("no way to fill a texture in this game build");
        var array = Il2CppApi.array_new(element.Ptr, (nuint)(method == bytes ? rgba.Length : rgba.Length / 4));
        fixed (byte* p = rgba)
            Buffer.MemoryCopy(p, (void*)Il2Cpp.ArrayData(array), rgba.Length, rgba.Length);
        method.Invoke(tex, array);
    }

    public void Dispose()
    {
        Cleanup.Run(
            () => { if (Alive(qrTexture)) Unity.Destroy(qrTexture!.Target); },
            () => canvas?.Dispose(), () => holder?.Dispose(),
            () => panel?.Dispose(), () => qrImage?.Dispose(), () => tagBack?.Dispose(), () => tagBackText?.Dispose(),
            () => tag?.Dispose(), () => tagText?.Dispose(), () => caption?.Dispose(), () => qrTexture?.Dispose());
        canvas = holder = null;
        panel = qrImage = tag = tagText = tagBack = tagBackText = caption = qrTexture = null;
        qrFor = shownTag = "";
    }
}
