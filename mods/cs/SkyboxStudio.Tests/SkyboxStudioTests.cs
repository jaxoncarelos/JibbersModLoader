using JibbersSkyStudio;
using System.Reflection;

static class SkyboxStudioTests
{
    [Test]
    static void PresetsAreUniqueAndDefaultIsNative()
    {
        var mod=new SkyStudioMod();
        Assert.Equal("skybox_studio",mod.Id);
        Assert.Equal("Skybox Studio",mod.Name);
        var presets=(string[])typeof(SkyStudioMod).GetField("Presets",BindingFlags.Static|BindingFlags.NonPublic)!.GetValue(null)!;
        Assert.Equal(16,presets.Length);
        Assert.Equal("Map default",presets[0]);
        Assert.Equal(16,presets.Distinct().Count());
        Assert.Equal(3,mod.Settings.Count());
    }

    [Test]
    static void ModCanBeCreatedWithoutCustomSdk()
    {
        var mod=new SkyStudioMod();
        Assert.True(mod.Description.Contains("15"));
        Assert.True(mod.Settings.Any(s=>s.Key=="rotation"));
        Assert.True(mod.Settings.Any(s=>s.Key=="brightness"));
    }
}
