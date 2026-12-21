# SceneTransitions

Smoother zone changes for School of Dragons. The game cuts straight to the loading screen and straight back out of
it; with this mod:

- **Fades**: the screen fades to black and into the loading screen, then to black again and into the new zone.
- **Walking through portals**: walk into a portal and the player keeps going through it (walking straight ahead, or
  flying straight on) while the screen fades, without the key held; the camera stays where it was.
- **Sound** (optional): the old zone's sound fades out with the picture; the new zone's sounds wait for its fade-in
  and start from their beginning then.
- **No stutter in the fades**: the game's heavy steps happen while the screen is black or the loading screen is up.
- **Zone startup hidden** (optional): a new zone stutters through its first moments (frames of 0.2-0.9 s, with or
  without the mod); the loading screen stays up until it runs smoothly (3 s at most, usually under a second).

A BepInEx 5 plugin for the SoDOff School of Dragons client. It needs no other mod.

## Install

You need the SoDOff School of Dragons client on Windows (or Linux with Wine).

1. **BepInEx 5 (x86)**, if you don't have it yet: download `BepInEx_win_x86_5.4.23.x.zip` from
   [BepInEx's releases](https://github.com/BepInEx/BepInEx/releases) (the **x86** one: the game is 32-bit) and unzip it
   into the game's folder, the one with `DOMain.exe` in it. Start the game once and close it: BepInEx makes its
   folders (`BepInEx/plugins`, `BepInEx/config`).
   On Linux with Wine, also set the `winhttp` DLL override to "native, builtin" (`winecfg` → Libraries), or BepInEx
   won't load.
2. Download **`SceneTransitions-0.1.0.zip`** from this repository's [Releases](../../releases) and unzip it into the
   game's folder. It holds one file, `BepInEx/plugins/SceneTransitions/SceneTransitions.dll`.
3. Start the game. To check it loaded: `BepInEx/LogOutput.log` has `Loading [Scene Transitions 0.1.0]`.

**Uninstall**: delete `BepInEx/plugins/SceneTransitions/`. Its settings stay in
`BepInEx/config/sodmods.scenetransitions.cfg`.

PC only (BepInEx doesn't run on the Android client). Tested on Linux (Wine); not yet on Windows.

## Settings

With [ModSettings](https://github.com/owenpalmer/ModSettings) they're in the Settings window's Mods tab (section
Fade) and apply at once; without it, edit `BepInEx/config/sodmods.scenetransitions.cfg` while the game is closed.

| Entry | Default | |
|---|---|---|
| Fade scene transitions | on | the fades, the walk-through and everything below |
| Transition length | 0.5 | seconds for a whole transition: half fading out, half fading in (0.1-3) |
| Fade sound | on | sound fades with the picture; the new zone's sounds start with its fade-in. Off: cut as in the game |
| Hide zone startup | on | keep the loading screen up until the new zone runs smoothly. Off: fade out as soon as the game is ready |

## How it works (`Fade.cs`)

Unity draws nothing while the main thread is busy, so a fade can only be smooth if none of the game's heavy steps
happen while it's on screen. The overlay is IMGUI (drawn after every camera) from the plugin's `OnGUI`; its phases:
**Out** (black growing), **Black** (held), **In** (black thinning), and **Settle** (the loading screen kept while
the new zone starts up).

Opening (leaving a zone):
- A plain portal (`ObTrigger` with a level): its `DoTriggerAction` (hide the avatar, its camera and HUD, then
  `LoadLevel`) waits for black. Meanwhile the movement input is forced (`GameInput.Update` postfix: Vertical 1 on the
  ground, 0 in the air; `AvAvatarController`'s own readers get inlined, so patching them does nothing) and the
  camera's follow script (`CaAvatarCam`) is off. The fade-out runs over the live scene.
- Anything else calling `RsResourceManager.LoadLevel`: the whole call waits for black (it cuts the sound, builds the
  loading screen, then tears the old scene down: ~0.25 + 0.2 + 0.3 s of frozen frames). The fade-out is drawn over
  a copy of the last frame shown: the screen is copied on the GPU at the end of every frame while no fade runs
  (`ScreenCapture.CaptureScreenshotIntoRenderTexture`), since callers may hide things just before `LoadLevel`.

Loading:
- Black lasts until the level's `TransitionToLevel` step has run, no bundles are being opened
  (`UtWWWAsync` pending counts) and 10 quick frames (< 50 ms) have passed in a row; 1.5 s at most.
- The scene's background load (`ProcessLevelLoad`: Unity does part of it on the main thread, frames up to
  ~0.15 s) doesn't start while a fade is on screen, and switching the scene on (~0.4 s) waits too
  (`allowSceneActivation`).
- Async loading priority is held to Normal (10 ms a frame) while a fade is on screen if something (FastLoad) set
  it higher.

Closing (into the new zone):
- `DestroyLoadScreen` is answered at once (the game carries on) but done once the screen is black. Before the
  fade-out starts, the loading screen is kept until 10 quick frames in a row and no bundle work (Settle, 3 s at
  most; "Hide zone startup"). The memory cleanup `DestroyLoadScreen` starts (`UnloadUnusedAssets` + GC) runs while
  black.

Sound:
- The master volume (`AudioListener.volume`) follows the fade out of the old zone, stays at 0 through black and the
  loading screen, and fades back with the new zone. The game's sound cut (`SnChannel.KillAll`, in `LoadLevel`)
  comes at black.
- New sounds in between are held: `SnChannel.Play()` calls are recorded instead (a channel the game stops
  meanwhile is dropped) and played when the new zone starts fading in; sources that start by themselves (play on
  awake, not `SnChannel`) are paused the frame they start and resumed then. Pausing all audio
  (`AudioListener.pause`) doesn't work: playing sources then report they've stopped and `SnChannel` drops them as
  finished.

Safety: held game steps run when the fade reaches black, and also whenever the mod is switched off or reloaded. A
fade-out ends at most 1 s late however slow the frames (an unfocused window runs at ~1 fps), and nothing is held
unless the plugin's `Update` ran in the last 3 frames, so the game never waits on a stuck fade.

`Fade.LastSoundRelease` (REPL) says what the last fade-in started.

## Measured (3 s transitions, FastLoad off, Wine/DXVK laptop)

Six portal trips over five zones (first visits to Training and Wilderness included): 0-3 of ~350 frames on screen
during fades over 33 ms, worst 54 ms; the 420-730 ms frames all on black or the loading screen. The loading screen
stayed 0.2-0.9 s after the game was ready. The game's own zone startup, fade off: frames of 450-590 ms in the first
second or two.

## Building

With the .NET SDK (6 or later), against your own game folder:

```bash
dotnet build -c Release -p:GameDir="C:/Games/School of Dragons" -p:BepInExDir="C:/Games/School of Dragons/BepInEx"
```

The DLL is `bin/Release/SceneTransitions.dll`.

## Hot reload

`sod reload SceneTransitions`. The plugin's `Update`/`OnGUI` call whichever build installed last (AppDomain slots);
the screen copy runs as a coroutine on the plugin. `Install` takes the plugin as the coroutine host: in `Awake`,
`Chainloader.PluginInfos[Guid].Instance` isn't set yet (an exception there switches the component off).
Switching the mod off and on in the Mods tab after a hot reload goes back to the build installed at launch (its
`OnModEnable` is the launch copy's); `sod restart` installs the latest.

## License

MIT (see `LICENSE`). School of Dragons and its assets belong to their owners; this repository contains none of them.
