using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Logging;
using HarmonyLib;

namespace SoDMods.SceneTransitions;

/// <summary>
/// Scene changes the game makes with a cut, made smoother. First feature: a fade to black and back around the
/// loading screen, both when it opens and when it closes (<see cref="Fade"/>).
/// </summary>
[BepInPlugin(Guid, Name, Version)]
public class Plugin : BaseUnityPlugin
{
    public const string Guid = "sodmods.scenetransitions";
    public const string Name = "Scene Transitions";
    public const string Version = "0.1.0";
    internal static readonly Harmony Harmony = new(Guid);

    private static ManualLogSource log;
    /// <summary>Works in a hot-reloaded copy too (whose Awake never runs).</summary>
    internal static ManualLogSource Log => log ??= BepInEx.Logging.Logger.CreateLogSource(Name);

    private void Awake()
    {
        log = Logger;
        Fade.Install(Config, this);   // PluginInfos[Guid].Instance is only set once Awake returns
    }

    // Run by whichever build installed last (a hot-reloaded build can't add a MonoBehaviour of its own).
    private void Update() => (System.AppDomain.CurrentDomain.GetData(Fade.UpdateSlot) as System.Action)?.Invoke();

    private void OnGUI() => (System.AppDomain.CurrentDomain.GetData(Fade.GuiSlot) as System.Action)?.Invoke();

    private void OnModDisable() => Fade.Uninstall();

    private void OnModEnable() => Fade.Install(Config, this);
}

/// <summary>`sod reload SceneTransitions`: undo the previous version, install this one.</summary>
public static class HotReload
{
    public static string Run()
    {
        var plugin = Chainloader.PluginInfos[Plugin.Guid].Instance;
        return Fade.Install(plugin.Config, plugin);
    }
}
