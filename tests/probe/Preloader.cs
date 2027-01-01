using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using Mono.Cecil;
using Sandbox.Engine.Networking;
using VRage.Game;
using VRage.GameServices;

// Magnetar looks for it outside any namespace. It runs before the server loads its world, which a
// plugin's Init doesn't.
//
// Lets the test server load the Hangar mod from this working copy: a dedicated server refuses mods
// without a Workshop id and downloads the others. The mod has a made-up id, and the rig links it into
// the server's Mods folder, where ModItem.GetPath looks for an item without a download. The clients
// have the same from Remote.
public static class Preloader
{
    public static IEnumerable<string> TargetDLLs { get; } = new string[0];

    public static void Patch(AssemblyDefinition assembly) { }

    public static void Finish() =>
        new Harmony("HangarProbe.LocalMods").Patch(
            AccessTools.Method(
                typeof(MyWorkshop),
                nameof(MyWorkshop.DownloadWorldModsBlockingInternal)
            ),
            prefix: new HarmonyMethod(typeof(Preloader), nameof(UseLocalMods))
        );

    private static bool UseLocalMods(
        List<MyObjectBuilder_Checkpoint.ModItem> mods,
        ref MyWorkshop.ResultData __result
    )
    {
        if (mods == null || mods.Count == 0)
            return true;
        for (var i = 0; i < mods.Count; i++)
        {
            var mod = mods[i];
            var path = mod.GetPath();
            if (!Directory.Exists(path))
                return true;
            var item = new MyWorkshopItem { Id = mod.PublishedFileId, Title = mod.Name };
            AccessTools
                .PropertySetter(typeof(MyWorkshopItem), nameof(MyWorkshopItem.Folder))
                .Invoke(item, new object[] { path });
            mod.SetModData(item);
            mods[i] = mod;
        }
        __result = new MyWorkshop.ResultData(MyGameServiceCallResult.OK, false);
        return false;
    }
}
