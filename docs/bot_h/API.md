<!-- 由 tools/rtbot/gen_api.py 从代码生成（命令的 [BotCommand] / [BotParam] 标注和 Python 文档字符串），不要手改 -->

# 渲染 bot API：H

H = 彻底脱光、H 场景、换体位、H 动作、抽插、射精和其他体液发射。只在这个目录，Python 里是独立的类 `kksbot.h.HBot`；非 H 的部分见 [docs/bot/API.md](../bot/API.md)。

## Python：`kksbot.h.HBot`

A script's handle for H work. As kksbot.Bot, plus the H keys in jobs and the fluid settings.

caps: 'config' (bridge settings), 'fluids' (body fluids fired: the test jet, the H liquids' tests, ejaculation).

    from kksbot.h import HBot
    with HBot(caps=['config', 'fluids']) as h:
        h.job('lying', mode='freeh', heroine=card, outfit=1, pose='aibu/1/kha_f_01', nude=True, shots='bodyonly',
              bodyviews='cf_j_spine01@0.4@-45@40')

### `job(name, **keys)`

Runs one job, H keys allowed (mode=freeh, pose, hmotion, nude, siru, malesilhouette; docs/bot_h/H与射精.md).

### `hscene(name, **keys)`

Loads a Free H scene and keeps it for shots(), pose(), motion(), nude(), finish(): heroine, outfit, map /
mapmatch, timezone, pose, hmotion, malesilhouette, nude, siru, mouth, sweat, lights, settle (docs/bot_h).
direct=0: through the title's Free H menu as before 2026-11-18 (the default enters Free H directly: the same H scene,
no menu scene, no fixed waits - WP9 9B).

### `reset()`

The kept H scene back to its load in place, no reload (2026-11-18, WP9 9D): the liquid reset (every particle, the
wetness on every surface, the liquid line's LiquidApi.ResetAll), the game's body fluid layers, the position, the held
motion and the clothes as at the load; the next hscene with the same keys reuses it. Settings the script holds stay.
Then shots as after a load (they wait by conditions). Returns what was put back.

### `pose(pose)`

The kept H scene's position: '<mode>/<id>[/<female controller>]', e.g. 'aibu/1/kha_f_01' (lying on her back),
'sonyu/1'. The scene may move her: frame after it. Returns the animation, its state, her hips' position.

### `motion(motion='')`

The kept H scene's motion held: '<state>[@<speed 0-1>]', e.g. 'WLoop@0.5'; '' stops holding it.

### `nude(on=True)`

The kept H scene's heroine fully undressed (on=False: dressed again).

### `clothes(states=None, who=0, **by_name)`

Pieces of clothes put in a state as the game's clothes buttons do: on (0), half (1: a top lifted, a bottom or
shorts pulled aside, where the piece has a half state) or off (2). states: {kind: state} with kind 0 top, 1 bottom,
2 bra, 3 shorts, 4 gloves, 5 pantyhose, 6 socks, 7 shoes - or by name: clothes(top=1, bra=1, bottom=1, shorts=1).
Nothing given: only the report. Returns {'states': {name: state}, 'worn': [names], 'half': [names with a half
state], 'refused': [why a piece was left alone]}.

### `finish(inside=False)`

The game's own finish (M_OUT_Start, or M_IN_Start inside): the game's emitter fires as the animation passes 0.8.
Needs caps=['fluids'] and the male drawn (malesilhouette), not hidden.

### `set_fluid(section, key, value)`

A body-fluid setting (the test jet, H liquids' tests, ejaculation) until the script ends; needs caps=['config',
'fluids'].

## 游戏里的命令（h 模块）

### `clothes`

Pieces of a kept scene's character's clothes put in a state, as the game's clothes buttons do (ChaControl.SetClothesState): on, half (a top lifted, a bottom or shorts pulled aside - where the piece has a half state) or off. A state the piece does not have is left alone and reported. Result: each kind's state now, the kinds she wears and the kinds that have a half state.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `states` | string |  |  | kind:state pairs, commas between; kind 0 top, 1 bottom, 2 bra, 3 shorts, 4 gloves, 5 pantyhose, 6 socks, 7 shoes; state 0 on, 1 half, 2 off (3: some pieces' second half state). Empty: report only |
| `who` | int | `0` |  | the character (an H scene: 0 = the heroine; the main game: the member's place) |

### `finish`

需要的能力：`fluids`

The game's own finish in the kept H scene: its action processor plays M_OUT_Start (outside) or M_IN_Start (inside), as the game's buttons do; the game's emitter fires as the animation passes 0.8. The male must be drawn (malesilhouette): hidden, his animator does not follow and the emitter sits elsewhere. The motion hold is stopped first. Result: the state played.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `inside` | bool | `false` |  | M_IN_Start instead of M_OUT_Start |

### `fluid_set`

需要的能力：`config,fluids`

A body-fluid setting (the liquid line's test jet, the H liquids' tests, ejaculation) changed until the script says bye.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `section` | string |  |  | the config's section, e.g. Liquid or Skin |
| `key` | string |  |  | the setting's name, e.g. Test emitter |
| `value` | string |  |  | as the config file would have it |

### `hscene`

Loads a Free H scene and keeps it: the Free H keys of the job format (heroine, outfit, map / mapmatch, timezone, pose, hmotion, malesilhouette, nude, siru, mouth, sweat, lights, settle; docs/bot_h). Then shots, pose, motion, nude and finish work on it.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `text` | string |  |  | the scene's keys, one per line (name= gives the pictures' prefix) |

### `motion`

The kept H scene's motion: the state played by its action processor and its speed held every frame (WLoop, SLoop: the insertion's loops); empty: the hold stopped.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `motion` | string |  |  | <animator state>[@<speed 0-1>], e.g. WLoop@0.5; empty to stop holding |

### `nude`

The kept H scene's heroine fully undressed, or dressed again.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `on` | bool | `true` |  | true: all clothes off; false: all on |

### `pose`

The kept H scene's position changed as the game's position list does it (the scene may move her to another H point: frame after it). Result: the animation, its state, where her hips are.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `pose` | string |  |  | <mode>/<id>[/<female controller>], e.g. aibu/1/kha_f_01 (lying on her back), sonyu/1 |

### `reset`

The kept H scene back to its load, in place (no reload): the liquid reset (every particle, the wetness on every surface), the game's body fluid layers, the position, the held motion and the clothes as at the load; the scene counts as untouched again (the same hscene keys reuse it). Then frame as after a load (shots wait by conditions). Result: what was put back.
