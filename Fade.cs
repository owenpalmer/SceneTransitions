using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace SoDMods.SceneTransitions;

/// <summary>
/// Fade to black and back when the loading screen opens and when it closes, with the game's sound if wanted.
///
/// Unity can't draw while the main thread is busy, so a fade only stays smooth if none of the game's heavy steps
/// happen while it's on screen. Those steps are moved to where the screen is fully black:
///
/// - Opening: <c>RsResourceManager.LoadLevel</c> cuts the sound, builds the loading screen (~0.25 s, then ~0.2 s more
///   for its picture) and a few frames later tears the old scene down (~0.3 s more). The whole call waits until the
///   screen is black; the fade-out is drawn over a copy of the last frame shown (the screen is copied on the GPU at the
///   end of every frame; portals hide the avatar's camera and the HUD just before calling <c>LoadLevel</c>, so it
///   can't be rendered again).
/// - Portals (a plain <c>ObTrigger</c> with a level): the trigger's own steps (hide the avatar, its camera and the
///   HUD, then <c>LoadLevel</c>) wait for black too, so the fade-out runs over the live scene, and the player keeps
///   going through the portal: walking straight ahead, or flying straight on (the movement input is forced), while
///   the camera stays where it was (its follow script, <c>CaAvatarCam</c>, is off until black).
/// - Loading: the new scene's background load (<c>ProcessLevelLoad</c>: Unity does part of it on the main thread,
///   frames up to ~0.15 s) doesn't start while a fade is on screen, and switching it on (one ~0.4 s frame) waits too
///   (<c>allowSceneActivation</c>).
/// - Closing: <c>DestroyLoadScreen</c> is answered at once but done once the screen is black. The new zone's first
///   frames are slow (~0.2 s each), so the loading screen stays until a few quick frames in a row, then fades out
///   (live), then goes, and the memory cleanup it starts (<c>UnloadUnusedAssets</c> + GC, ~0.3 s) runs while black.
///
/// - Async loading: FastLoad gives it up to 50 ms of every frame while loading (High); while a fade is on screen it's
///   held to Normal (10 ms), then given back.
///
/// Sound (if faded): the master volume (<c>AudioListener.volume</c>) follows the picture out of the old zone, stays
/// at 0 through black and the loading screen, and comes back with the fade into the new zone. The new zone's sounds
/// wait for that fade-in, so they're heard from their start: the game's sounds (<c>SnChannel.Play</c>) are held and
/// played then (a channel the game stops meanwhile is dropped), and the scene's own sources that start by themselves
/// are paused the frame they start and resumed then. (Pausing all audio instead, <c>AudioListener.pause</c>, makes
/// every playing source report it stopped, and <c>SnChannel</c> then drops it as finished.)
///
/// Black is held until the game has drawn 10 quick frames in a row and nothing heavy is waiting (the level's
/// <c>TransitionToLevel</c> step, bundles being opened, a scene ready to switch on, the closing memory cleanup;
/// 1.5 s at most), then it fades in. The loading screen is kept the same way (3 s at most) before fading out. Frames that take long anyway count as one frame, so the fade pauses instead of jumping. The
/// overlay is IMGUI, drawn after all cameras.
/// </summary>
internal static class Fade
{
    public const string UpdateSlot = "sodmods.scenetransitions.update";
    public const string GuiSlot = "sodmods.scenetransitions.gui";
    private const string StopSlot = "sodmods.scenetransitions.stop";

    private const float SlowFrame = 0.05f;      // a frame longer than this is a stall: the fade moves as for one frame
    private const float StallStep = 1f / 60f;
    private const int SteadyFrames = 10;        // quick frames in a row before a fade starts (from black, or the loading screen)
    private const float MaxBlack = 1.5f;        // seconds black is held at most
    private const float MaxSettle = 3f;         // seconds the loading screen is kept for quick frames at most
    private const float MaxOutExtra = 1f;       // a fade-out (which holds the game's steps) ends this late at most

    private enum Phase { Idle, Settle, Out, Black, In }   // Settle: the loading screen waits for quick frames

    private static ConfigEntry<bool> enabled;
    private static ConfigEntry<float> length;
    private static ConfigEntry<bool> fadeSound;
    private static ConfigEntry<bool> hideStartup;

    private static Phase phase = Phase.Idle;
    private static float darkness;                 // 0..1
    private static float phaseStart;               // realtimeSinceStartup
    private static int steady;
    private static bool showSnapshot;              // fading out over the frozen last frame (opening) or live (closing)
    private static bool closing;                   // into a zone: black waits for the memory cleanup too
    private static readonly List<Action> atBlack = new();
    private static readonly List<Action> afterFade = new();   // run once no fade is on screen (black or none)
    private static bool destroyHeld;
    private static float volumeBefore = -1f;       // AudioListener.volume before the fade; -1: not touched
    private static bool silentUntilZone;           // from leaving a zone until the new one fades in: no sound
    private static readonly List<SnChannel> heldChannels = new();   // asked to play while silent
    private static readonly List<AudioSource> heldSources = new();  // started by themselves while silent: paused

    // New sounds wait: from black (the old zone's sounds fade out with it and are cut there) to the new zone's fade-in.
    private static bool SoundHeld => silentUntilZone && !(phase == Phase.Out && !closing);

    private static bool levelHeld, triggerHeld, autoWalk, inProcessLevelLoad, bypass;
    private static bool awaitingTransition;        // the level was asked for while black: TransitionToLevel stalls next
    private static ThreadPriority? priorityBefore; // backgroundLoadingPriority, while a fade on screen holds it lower
    private static Behaviour stillCamera;          // the camera's follow script, off while the player walks on
    private static int lastTick = -1000;           // Time.frameCount of the last Tick

    /// <summary>The plugin's Update is running (it calls Tick), so whatever is held will be let go. If it ever
    /// stops (the component switched off), nothing more is held: the game must never wait on a fade that's stuck.</summary>
    private static bool Ticking => Time.frameCount - lastTick <= 3;
    private static AsyncOperation sceneLoad;
    private static AccessTools.FieldRef<bool> unloadPending;

    private static RenderTexture snapshot;   // the last frame shown, or the screen rendered again
    private static bool snapshotIsLastFrame; // copied from the screen: upside down on Direct3D
    private static int snapshotFrame = -1;   // Time.frameCount it was copied at
    private static Coroutine copier;
    private static MonoBehaviour copierHost;

    public static string Install(ConfigFile config, MonoBehaviour host)
    {
        Uninstall();
        enabled = config.Bind("Fade", "Fade scene transitions", true,
            "Fade to black and back when a loading screen opens and when it closes, instead of a cut. The game's " +
            "heavy steps (unloading the old zone, cleaning up memory) wait until the screen is black, so the fade " +
            "never stutters");
        length = config.Bind("Fade", "Transition length", 0.5f, new ConfigDescription(
            "Seconds for a whole transition: half fading out to black, half fading in to the next screen",
            new AcceptableValueRange<float>(0.1f, 3f)));
        fadeSound = config.Bind("Fade", "Fade sound", true,
            "Fade the game's sound and music out and back in with the picture, instead of cutting it");
        hideStartup = config.Bind("Fade", "Hide zone startup", true,
            "Keep the loading screen up while a new zone stutters through its first moments (until it runs smoothly, " +
            "3 s at most; usually under a second), so the stutter isn't seen. Off: the fade starts as soon as the " +
            "game is ready");

        var rm = typeof(RsResourceManager);
        unloadPending = AccessTools.StaticFieldRefAccess<bool>(AccessTools.Field(rm, "mUnloadUnusedAssets"));
        Patch(AccessTools.Method(rm, nameof(RsResourceManager.LoadLevel), new[] { typeof(string), typeof(bool) }),
              nameof(LoadLevelPrefix), null);
        Patch(AccessTools.Method(typeof(ObTrigger), nameof(ObTrigger.DoTriggerAction)), nameof(DoTriggerActionPrefix), null);
        Patch(AccessTools.Method(typeof(GameInput), nameof(GameInput.Update)), null, nameof(GameInputPostfix));
        Patch(AccessTools.Method(typeof(SnChannel), nameof(SnChannel.Play), Type.EmptyTypes), nameof(ChannelPlayPrefix), null);
        Patch(AccessTools.Method(typeof(SnChannel), nameof(SnChannel.Stop), Type.EmptyTypes), nameof(ChannelStopPrefix), null);
        Patch(AccessTools.Method(rm, nameof(RsResourceManager.TransitionToLevel)), null, nameof(TransitionToLevelPostfix));
        Patch(AccessTools.Method(rm, "ProcessLevelLoad"), nameof(ProcessLevelLoadPrefix), nameof(ProcessLevelLoadPostfix));
        Patch(AccessTools.Method(typeof(RsAsyncMonitor), nameof(RsAsyncMonitor.AddTarget)), nameof(AddTargetPrefix), null);
        Patch(AccessTools.Method(rm, nameof(RsResourceManager.DestroyLoadScreen)), nameof(DestroyLoadScreenPrefix), null);

        var domain = AppDomain.CurrentDomain;
        domain.SetData(UpdateSlot, (Action)Tick);
        domain.SetData(GuiSlot, (Action)Draw);
        domain.SetData(StopSlot, (Action)TearDown);
        copierHost = host;
        lastTick = Time.frameCount;
        copier = copierHost.StartCoroutine(CopyFrames());
        return "installed";
    }

    private static void Patch(System.Reflection.MethodBase method, string prefix, string postfix) =>
        Plugin.Harmony.Patch(method, prefix == null ? null : new HarmonyMethod(typeof(Fade), prefix),
                             postfix == null ? null : new HarmonyMethod(typeof(Fade), postfix));

    public static void Uninstall()
    {
        Plugin.Harmony.UnpatchSelf();
        var domain = AppDomain.CurrentDomain;
        (domain.GetData(StopSlot) as Action)?.Invoke();   // the previous build's fade, if a hot reload replaced it
        domain.SetData(UpdateSlot, null);
        domain.SetData(GuiSlot, null);
        domain.SetData(StopSlot, null);
        TearDown();
    }

    private static void TearDown()
    {
        LetSoundsGo();
        if (copier != null && copierHost != null)
            copierHost.StopCoroutine(copier);
        copier = null;
        Stop();   // runs anything still held: the game must never be left waiting
        ReleaseSnapshot();
    }

    // ---- the game's steps ----

    // LoadLevel returns at once while a level is on its way; a loading screen already up (the login flow keeps one
    // between screens) means nothing changes on screen. Otherwise the whole call waits for black, and calls made
    // meanwhile are dropped, as the game drops them while a level loads.
    private static bool LoadLevelPrefix(string inLevel, bool skipMMOLogin)
    {
        if (bypass)
        {
            if (phase == Phase.Black && !RsResourceManager.pLevelLoading)
                awaitingTransition = true;
            return true;
        }
        if (levelHeld)
            return false;
        if (!enabled.Value || !Ticking || RsResourceManager.pLevelLoading || RsResourceManager.pLevelLoadingScreen)
            return true;
        if (!fadeSound.Value)
            SnChannel.KillAll();   // the sound cuts now, as without the mod
        Begin(opening: true);
        if (phase == Phase.Black)
            return true;
        levelHeld = true;
        AtBlack(() =>
        {
            levelHeld = false;
            RsResourceManager.LoadLevel(inLevel, skipMMOLogin);
        });
        return false;
    }

    // A portal: the player walks on through it while the screen fades, then the trigger does what it does (hide the
    // avatar, LoadLevel). Only plain ObTriggers: replaying a subclass would run its own steps twice.
    private static bool DoTriggerActionPrefix(ObTrigger __instance, GameObject other)
    {
        if (bypass || __instance.GetType() != typeof(ObTrigger) || string.IsNullOrEmpty(__instance._LoadLevel))
            return true;
        if (triggerHeld || levelHeld)
            return false;
        if (!enabled.Value || !Ticking || RsResourceManager.pLevelLoading || RsResourceManager.pLevelLoadingScreen)
            return true;
        Begin(opening: true, live: true);
        if (phase == Phase.Black)
            return true;
        triggerHeld = autoWalk = true;
        HoldCamera(true);
        AtBlack(() =>
        {
            triggerHeld = autoWalk = false;
            HoldCamera(false);
            if (__instance != null)
                __instance.DoTriggerAction(other);
        });
        return false;
    }

    // As if the keys were held: walking, forward and no turning; flying (Vertical pitches), straight on. Set where
    // the game reads the keys and the on-screen joystick each frame (AvAvatarController's own readers get inlined).
    private static void GameInputPostfix(GameInput __instance)
    {
        if (!autoWalk || (__instance._Name != "Vertical" && __instance._Name != "Horizontal"))
            return;
        var controller = AvAvatar.pObject != null ? AvAvatar.pObject.GetComponent<AvAvatarController>() : null;
        var flying = controller != null && (controller.IsFlyingOrGliding() || controller.pSubState == AvAvatarSubState.UWSWIMMING);
        __instance._Value = __instance._Name == "Vertical" && !flying ? 1f : 0f;
    }

    private static void HoldCamera(bool hold)
    {
        if (hold)
        {
            var camera = AvAvatar.pAvatarCam != null ? AvAvatar.pAvatarCam.GetComponent<CaAvatarCam>() : null;
            if (camera != null && camera.enabled)
            {
                camera.enabled = false;
                stillCamera = camera;
            }
        }
        else
        {
            if (stillCamera != null)
                stillCamera.enabled = true;
            stillCamera = null;
        }
    }

    // ---- sound held until the new zone fades in ----

    private static bool ChannelPlayPrefix(SnChannel __instance)
    {
        if (bypass || !SoundHeld)
            return true;
        if (!heldChannels.Contains(__instance))
            heldChannels.Add(__instance);
        return false;
    }

    private static void ChannelStopPrefix(SnChannel __instance) => heldChannels.Remove(__instance);

    // Sources that play by themselves (play on awake), not through SnChannel: paused the frame they start.
    private static void HoldNewSources()
    {
        foreach (var source in UnityEngine.Object.FindObjectsOfType<AudioSource>())
        {
            if (!source.isPlaying || heldSources.Contains(source) || source.GetComponent<SnChannel>() != null)
                continue;
            source.Pause();
            heldSources.Add(source);
        }
    }

    internal static string LastSoundRelease = "";   // for checking from the REPL: what the last fade-in started

    private static void LetSoundsGo()
    {
        silentUntilZone = false;
        if (heldChannels.Count + heldSources.Count > 0)
            LastSoundRelease = $"{DateTime.Now:HH:mm:ss} started {heldChannels.Count} held sounds " +
                $"({string.Join(", ", heldChannels.Where(c => c != null).Select(c => c.pClipName))}), resumed {heldSources.Count} sources " +
                $"({string.Join(", ", heldSources.Where(a => a != null && a.clip != null).Select(a => a.clip.name))})";
        var channels = heldChannels.ToArray();
        heldChannels.Clear();
        foreach (var channel in channels)
            if (channel != null && channel.pInUse)
                Run(channel.Play);
        foreach (var source in heldSources)
            if (source != null)
                source.UnPause();
        heldSources.Clear();
    }

    private static void TransitionToLevelPostfix()
    {
        awaitingTransition = false;
        steady = 0;
    }

    // Starts the scene's background load: not while a fade is on screen.
    private static bool ProcessLevelLoadPrefix(string inLevel)
    {
        if (!bypass && phase is Phase.Out or Phase.In)
        {
            afterFade.Add(() => Traverse.Create(typeof(RsResourceManager)).Method("ProcessLevelLoad", inLevel).GetValue());
            return false;
        }
        inProcessLevelLoad = true;
        return true;
    }

    private static void ProcessLevelLoadPostfix() => inProcessLevelLoad = false;

    private static void AddTargetPrefix(AsyncOperation newTarget)
    {
        if (!inProcessLevelLoad || newTarget == null)
            return;
        sceneLoad = newTarget;
        GateSceneLoad();
    }

    // Switching the scene on stalls ~0.4 s: not while a fade is on screen.
    private static void GateSceneLoad()
    {
        if (sceneLoad == null)
            return;
        if (sceneLoad.isDone)
        {
            sceneLoad = null;
            return;
        }
        sceneLoad.allowSceneActivation = phase is not (Phase.Out or Phase.In);
    }

    // Bundles being opened or their assets being loaded: each finishing costs the main thread a moment.
    private static bool BundlesPending => UtWWWAsync.pPendingBundleProcessCount > 0 || UtWWWAsync.pPendingProcessCount > 0;

    private static bool SceneWaitingToSwitchOn => sceneLoad != null && !sceneLoad.isDone && sceneLoad.progress >= 0.9f;

    // While a zone loads the cleanup waits for the loading to finish, so it's only waited for when closing.
    // Answered at once (the game carries on as if the loading screen were gone), done once the screen is black.
    private static bool DestroyLoadScreenPrefix(ref bool __result)
    {
        if (bypass || !enabled.Value || !Ticking || !RsResourceManager.pLevelLoadingScreen)
            return true;
        if (destroyHeld)
        {
            __result = true;
            return false;
        }
        if (phase == Phase.Idle && hideStartup.Value)
        {
            closing = true;
            SetPhase(Phase.Settle);   // Tick starts the fade-out once the new zone runs smoothly
        }
        else
        {
            Begin(opening: false);
            if (phase == Phase.Black)
            {
                steady = 0;   // the cleanup it starts comes next: keep black until it's done
                return true;
            }
        }
        destroyHeld = true;
        AtBlack(() =>
        {
            destroyHeld = false;
            if (RsResourceManager.pLevelLoadingScreen)
                RsResourceManager.DestroyLoadScreen();
        });
        __result = true;
        return false;
    }

    private static void AtBlack(Action action)
    {
        if (phase == Phase.Black || phase == Phase.Idle)
            Run(action);
        else
            atBlack.Add(action);
    }

    private static void Run(Action action)
    {
        bypass = true;
        try { action(); }
        catch (Exception e) { Plugin.Log.LogError("A held game step failed: " + e); }
        finally { bypass = false; }
    }

    private static void RunAfterFade()
    {
        while (afterFade.Count > 0)
        {
            var action = afterFade[0];
            afterFade.RemoveAt(0);
            Run(action);
        }
    }

    private static void RunHeld()
    {
        while (atBlack.Count > 0)
        {
            var action = atBlack[0];
            atBlack.RemoveAt(0);
            Run(action);
        }
    }

    // ---- the fade ----

    // live: the screen keeps showing the game while it fades out (nothing has changed on it yet).
    private static void Begin(bool opening, bool live = false)
    {
        switch (phase)
        {
            case Phase.Out:
            case Phase.Black:
                return;   // on its way to black, or there: carry on
            case Phase.Idle:
            case Phase.Settle:
                closing = !opening;
                if (fadeSound.Value && volumeBefore < 0f)   // already held at 0 since the old zone: keep its volume
                    volumeBefore = AudioListener.volume;
                if (opening && volumeBefore >= 0f)
                    silentUntilZone = true;
                darkness = 0f;
                // The frame before this one (this one isn't drawn yet), copied at its end.
                var lastFrameReady = snapshot != null && snapshotIsLastFrame && snapshotFrame >= Time.frameCount - 1
                                     && snapshot.width == Screen.width && snapshot.height == Screen.height;
                showSnapshot = opening && !live && (lastFrameReady || Capture());
                if (opening && !live && !showSnapshot)
                    darkness = 1f;   // no picture: cut to black, then fade in
                break;
            case Phase.In:
                // From the darkness reached back to black. The copy of the last frame stopped when the fade started,
                // so a new opening renders the screen again.
                closing = !opening;
                showSnapshot = opening && !live && Capture();
                break;
        }
        SetPhase(Phase.Out);
        if (darkness >= 1f)
            ReachBlack();
    }

    private static void SetPhase(Phase next)
    {
        phase = next;
        if (phase == Phase.In && closing)
            LetSoundsGo();   // the new zone comes in: its sounds start with it
        phaseStart = Time.realtimeSinceStartup;
        steady = 0;
        GateSceneLoad();
        HoldLoadingPriority(phase is Phase.Out or Phase.In);
    }

    private static void HoldLoadingPriority(bool hold)
    {
        if (hold && priorityBefore == null && Application.backgroundLoadingPriority > ThreadPriority.Normal)
        {
            priorityBefore = Application.backgroundLoadingPriority;
            Application.backgroundLoadingPriority = ThreadPriority.Normal;
        }
        else if (!hold && priorityBefore != null)
        {
            if (Application.backgroundLoadingPriority == ThreadPriority.Normal)   // nobody changed it since
                Application.backgroundLoadingPriority = priorityBefore.Value;
            priorityBefore = null;
        }
    }

    private static void ReachBlack()
    {
        darkness = 1f;
        showSnapshot = false;
        SetPhase(Phase.Black);
        RunHeld();
        GateSceneLoad();
    }

    private static void Tick()
    {
        lastTick = Time.frameCount;
        if (phase == Phase.Idle)
        {
            // Silent since the old zone, and the loading screen went without a fade (the fade was switched off,
            // or something closed it another way): give the sound back.
            if (silentUntilZone && !RsResourceManager.pLevelLoadingScreen && !RsResourceManager.pLevelLoading)
            {
                LetSoundsGo();
                Stop();
            }
            else if (SoundHeld)
                HoldNewSources();
            return;
        }
        var dt = Time.unscaledDeltaTime;
        var step = (dt > SlowFrame ? StallStep : dt) / Mathf.Max(0.05f, length.Value * 0.5f);
        var inPhase = Time.realtimeSinceStartup - phaseStart;
        switch (phase)
        {
            case Phase.Settle:
                steady = dt > SlowFrame ? 0 : steady + 1;
                if ((steady >= SteadyFrames && !BundlesPending) || inPhase > MaxSettle)
                    Begin(opening: false);
                break;
            case Phase.Out:
                darkness += step;
                // The game's steps wait for this: don't let a slow game (an unfocused window) hold them long.
                if (darkness >= 1f || inPhase > length.Value * 0.5f + MaxOutExtra)
                    ReachBlack();
                break;
            case Phase.Black:
                steady = dt > SlowFrame ? 0 : steady + 1;
                var busy = steady < SteadyFrames || BundlesPending || awaitingTransition || SceneWaitingToSwitchOn || (closing && unloadPending());
                if (!busy || inPhase > MaxBlack)
                    SetPhase(Phase.In);
                break;
            case Phase.In:
                HoldLoadingPriority(true);   // FastLoad raises it when the level starts loading
                darkness -= step;
                if (darkness <= 0f)
                    Stop();
                break;
        }
        if (phase is not (Phase.Out or Phase.In))
            RunAfterFade();
        if (SoundHeld)
            HoldNewSources();
        GateSceneLoad();
        if (volumeBefore >= 0f)
            AudioListener.volume = silentUntilZone && !(phase == Phase.Out && !closing) ? 0f : volumeBefore * (1f - darkness);
    }

    private static void Stop()
    {
        RunAfterFade();
        if (atBlack.Count > 0)
            RunHeld();
        phase = Phase.Idle;
        darkness = 0f;
        showSnapshot = false;
        destroyHeld = false;
        levelHeld = triggerHeld = autoWalk = awaitingTransition = false;
        HoldCamera(false);
        HoldLoadingPriority(false);
        if (sceneLoad != null)
            sceneLoad.allowSceneActivation = true;
        sceneLoad = null;
        if (silentUntilZone && volumeBefore >= 0f)
            AudioListener.volume = 0f;   // the loading screen is up: silent until the new zone fades in
        else
        {
            if (volumeBefore >= 0f)
                AudioListener.volume = volumeBefore;
            volumeBefore = -1f;
        }
        snapshotFrame = -1;   // stale: the next copy comes at the end of this frame
    }

    private static void Draw()
    {
        if (phase is Phase.Idle or Phase.Settle || Event.current.type != EventType.Repaint)
            return;
        GUI.depth = -10000;   // over any other IMGUI
        var screen = new Rect(0, 0, Screen.width, Screen.height);
        var color = GUI.color;
        if (showSnapshot && snapshot != null)
        {
            GUI.color = Color.white;
            if (snapshotIsLastFrame && SystemInfo.graphicsUVStartsAtTop)   // screen copies come upside down there
                GUI.DrawTextureWithTexCoords(screen, snapshot, new Rect(0, 1, 1, -1), false);
            else
                GUI.DrawTexture(screen, snapshot, ScaleMode.StretchToFill, false);
        }
        GUI.color = new Color(0, 0, 0, darkness);
        GUI.DrawTexture(screen, Texture2D.whiteTexture, ScaleMode.StretchToFill, true);
        GUI.color = color;
    }

    // ---- the picture of the screen ----

    // The screen as shown (after IMGUI), kept for the next fade. Not while a fade is drawn over it.
    private static System.Collections.IEnumerator CopyFrames()
    {
        var endOfFrame = new WaitForEndOfFrame();
        while (true)
        {
            yield return endOfFrame;
            if (phase != Phase.Idle || !enabled.Value)
                continue;
            try
            {
                EnsureSnapshot();
                ScreenCapture.CaptureScreenshotIntoRenderTexture(snapshot);
                snapshotIsLastFrame = true;
                snapshotFrame = Time.frameCount;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("Couldn't copy the screen: " + e.Message);
                snapshotFrame = -1;
                yield break;
            }
        }
    }

    // Every camera that draws to the screen, rendered again now, in order.
    private static bool Capture()
    {
        try
        {
            var cameras = new List<Camera>();
            foreach (var camera in Camera.allCameras)
                if (camera.targetTexture == null)
                    cameras.Add(camera);
            if (cameras.Count == 0)
                return false;
            cameras.Sort((a, b) => a.depth.CompareTo(b.depth));

            EnsureSnapshot();
            snapshotIsLastFrame = false;
            snapshotFrame = -1;
            foreach (var camera in cameras)
            {
                camera.targetTexture = snapshot;
                try { camera.Render(); }
                finally { camera.targetTexture = null; }
            }
            return true;
        }
        catch (Exception e)
        {
            Plugin.Log.LogWarning("Couldn't take a picture of the screen: " + e.Message);
            return false;
        }
    }

    private static void EnsureSnapshot()
    {
        if (snapshot != null && snapshot.width == Screen.width && snapshot.height == Screen.height)
            return;
        ReleaseSnapshot();
        snapshot = new RenderTexture(Screen.width, Screen.height, 24, RenderTextureFormat.ARGB32) { name = "SceneTransitions snapshot" };
        snapshot.Create();
    }

    private static void ReleaseSnapshot()
    {
        if (snapshot != null)
        {
            snapshot.Release();
            UnityEngine.Object.Destroy(snapshot);
        }
        snapshot = null;
        snapshotFrame = -1;
    }
}
