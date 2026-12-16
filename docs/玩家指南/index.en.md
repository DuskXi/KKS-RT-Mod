# Player guide { #玩家指南 }

This section is for players who just want to "install it, start it, make it look good". You do not need to know programming or graphics-card jargon.
If you meet a word you do not understand, look it up in the [glossary](名词表.md).

## What this is { #这是什么 }

KKS RT Bridge is a mod (an add-on plugin that adds features to a game) for Koikatsu Sunshine.
Once installed, the lighting, shadows and reflections in the game are computed with [ray tracing](名词表.md#光追), and characters and rooms are drawn with this mod's own [shaders](名词表.md#着色器).

It works both in the main game and in Studio.

!!! info "Which shaders are taken over automatically"
    Vanilla Koikatsu, Vanilla Plus (`xukmi/*`), KKUTS / KKUSS, the Az family, the IBL family, Unity Standard, and the materials of rooms and Studio props are all recognized and taken over automatically.
    Shaders it has never seen are taken over too if their properties match; effects that do not match are left as they are. Your character cards are not changed.
    For the list, how it works and why, see [Which shaders are taken over automatically](接管哪些着色器.md).

## What you get { #能得到什么效果 }

Same place, same camera: on the left the vanilla game, on the right with this mod enabled (Anime style, default settings). The character is one of the game's official characters, in everyday clothes.

![In front of the guesthouse, daytime: left vanilla, right with the mod](img/compare-vanilla-daytime.jpg)

This character's brown hair turns more golden and orange in sunlight, clearly different from vanilla. This is a known issue at the moment.

![Inside the guesthouse, lamps at night: left vanilla, right with the mod](img/compare-vanilla-room.jpg)

- **One set of lights for everything**: rooms and characters share all lights. Wherever a lamp, window or the sun reaches, it is lit; shadows are computed by ray tracing.
- **Bounced light**: light bounced (with its colour) off walls, floors and furniture lights up characters and rooms.
- **Reflections**: floors, table tops, metal and glass reflect their surroundings according to how smooth they are.
- **Darker corners**: room corners, cloth folds, and the gaps between the body and hair or clothes get darker according to real occlusion.
- **Light in the air**: shafts of light from windows, beams between trees, haze in the distance.
- **Sky**: cumulus clouds and cloud shadows, a clear sky that changes with the sun's height, and a realistic night sky with stars and the moon.
- **Skin and hair**: light entering the skin comes out a few millimetres away, so the transition between light and shadow is softer; with backlight, ears and fingers glow red; clumped hair is drawn as individual strands.
- **Three picture styles**: Anime, Realistic, Photoreal, switched with one click. See [First time in the game](第一次进游戏.md#三种画面风格).
- **Upscaling (super resolution)**: render at a lower resolution first and then enlarge, for a higher frame rate. See [Smoother gameplay](让画面更流畅.md).

Each of the items above has a switch in the settings panel, named as it is called on the panel.

Skin, light and shadow are easier to see in close-ups. All of the following use the Anime style, default skin parameters, 4K output, and the game's official characters. Main-game pictures use DLSS Quality; the two Studio pictures use FSR Quality (DLSS is currently paused in Studio, see [Smoother gameplay](让画面更流畅.md#用-dlss)).

Crops from the 4K originals, indoor lamps at night:

![Skin detail: two skin tones, indoor lamps at night](img/skin-detail.jpg)

Daytime side light, the light-to-shadow transition and the shadows of hair strands:

![Daytime side light](img/portrait-sunlight.jpg)

Indoor lamps at night:

![Indoor lamps at night](img/portrait-lamp.jpg)

Evening:

![In front of the guesthouse in the evening](img/portrait-evening.jpg)

A scene built in Studio: a low setting sun, plus warm lamps and a cool spotlight:

![Studio: courtyard at dusk](img/studio-dusk.jpg)

![Studio: three characters in one frame](img/studio-group.jpg)

### Different locations { #不同的地点 }

Two more maps that come with the game: open sunny weather beside the lighthouse, and dappled tree shadows in a forest clearing. Both in Anime style, default settings, 4K output with DLSS Quality.

![Lighthouse, daytime](img/scene-lighthouse.jpg)

![Forest clearing, daytime](img/scene-forest.jpg)

To see what each setting looks like when changed on its own, see the comparison pictures in [Better-looking picture](让画面更好看.md).

!!! warning "This is a beta"
    - This mod is still under development and has only been tested on an NVIDIA RTX 4090 and Windows 11. Whether other GPUs work, and how fast, has not been tested yet.
    - Download: the **Releases** page of the GitHub repository. If there are no files there yet, nothing has been released yet.
    - The liquid simulation (ejaculation etc.) is still at an early stage, the result is still quite lacking, and it will keep being improved.

## Start in three steps { #三句话开始 }

1. Make sure your GPU supports ray tracing (see [Can my PC run it?](我的电脑能用吗.md)) and that BepInEx is already installed in the game.
2. Put the `KKS_RTBridge` folder from the release archive into `游戏文件夹\BepInEx\plugins\` (game folder\BepInEx\plugins\; see [Installation](安装.md)).
3. In the game, press **F7** to open the settings panel (see [First time in the game](第一次进游戏.md)).

## Pages in this section { #这一栏有哪些页 }

| Page | When to read it |
|---|---|
| [Can my PC run it?](我的电脑能用吗.md) | Before installing. GPU, VRAM and Windows requirements, and what happens if they are not met |
| [Installation](安装.md) | First install, updating to a new version, uninstalling |
| [First time in the game](第一次进游戏.md) | After installing. How to open the settings panel, what is on it, the three picture styles, the web controller |
| [Which shaders are taken over automatically](接管哪些着色器.md) | You want to know whether your cards and mods are supported, or a piece of clothing changed its look after enabling the mod |
| [Smoother gameplay](让画面更流畅.md) | It feels slow or the frame rate is low. Upscaling (FSR / DLSS) and other switches that affect the frame rate |
| [Better-looking picture](让画面更好看.md) | You want to tune the picture. The dozen or so most-used settings, explained in plain words |
| [FAQ and troubleshooting](常见问题与排查.md) | Something went wrong. Causes and fixes by symptom; where the log is; what to include in a report |
| [Known shortcomings, to-dos and performance optimizations](已知不足与计划.md) | What is not done well yet, what comes next, and which performance optimizations this mod makes to the vanilla game |
| [Glossary](名词表.md) | You see a word you do not understand |

!!! tip "Back up first"
    Before installing any mod, it is best to copy the whole game folder (at least the `BepInEx` and `UserData` folders) as a backup.
    This mod is a beta; with a backup you can always go back to how things were.
