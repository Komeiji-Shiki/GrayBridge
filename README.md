# GrayBridge

A BepInEx 5 plugin that exposes **Poly Bridge 3** over a local HTTP API, plus a small Python client, so that scripts or LLM agents can read a level, design a bridge, build it and run the simulation.

It was written so that an AI agent could build bridges on its own while a human watched, and so that the human could take over at any point. Every placement goes through the same validation the mouse uses, so the agent has to solve the level under the real rules.

[中文说明](#中文说明)

## What it does

- **Reads levels**: terrain polygons, anchors, build zones, budget and material limits, vehicles, checkpoints, the hydraulic phase timeline.
- **Builds bridges** through the game's own `AllowPlacement` / `TryFormEdgeBetweenJoints` checks. Build zones, budget, greyed-out materials and maximum edge lengths apply exactly as for a player. No cheat functions are used.
- **Full editing**: foundations (pillars), hydraulic pistons and phases, split joints, springs, erase, move, undo/redo, named snapshots.
- **Simulation control** on the physics clock: start, stop, pause, `run-until <t>`, speed. Per-edge peak stress with time stamps, break times, and `/sim/trace` for vehicle and object trajectories.
- **Presentation**: screenshots and on-screen messages, so the agent can show what it is doing.

### Whoever is at the controls owns the result

While the API is driving the game, nothing it does reaches your records: save slots, auto-save, campaign and weekly challenge progress, Steam leaderboard uploads and achievements are all held back. The guard releases on your first real key or mouse press, or after 60 seconds without API commands. A simulation started by the API stays guarded until it ends, so the agent's own runs never post a score under your account.

It does not care where the bridge came from. Take over a bridge the agent started, fix it or just press play yourself, and the run is yours: progress, leaderboard and achievements count as usual.

`pb.py status` shows `protectArmed`. After a game update, check the BepInEx log for `protect: missing ...` lines before trusting the guard.

### Local only

The server binds to `127.0.0.1` only. Requests carrying an `Origin` header (anything a web page sends) or a foreign `Host` (DNS rebinding) are refused, and plain `GET` is limited to read-only endpoints, so a browser tab cannot drive the game. File names in requests cannot leave the data folder.

## Bridges built by the agent

All built through this API, 0 breaks:

| Level | Cost / budget | Peak stress | Design |
|---|---|---|---|
| CR-10 | $19,431 / $24,000 | | Sagging Warren truss on a steel V pier |
| MM-09 | $14,554 / $34,000 | 81% | Double-leaf bascule bridge on hydraulics |
| MM-10 | $62,465 / $70,000 | 79% | Two foundations, three-span truss |
| DS-03 | $28,723 / $46,000 | | Spring-damped triangular frame that drops into place with its U-shaped base |
| RTA-03 | $69,806 / $85,000 | 97.5% | Gap in the deck between two foundations; the falling 200-mass anvil wedges between the foundation caps and becomes part of the road |

Blueprints are in [`designs/`](designs) and can be rebuilt with `python pb.py build designs/231_final.json --clear`.

## Requirements

- Poly Bridge 3 for Windows. Tested on **v1.3.4** (Unity 2022.3, Mono). The plugin reads some private fields by reflection, so other versions may need small fixes.
- [BepInEx 5.4.23.x](https://github.com/BepInEx/BepInEx/releases) for Unity Mono, x64.
- .NET SDK (any recent version; only its bundled C# compiler is used).
- Python 3.8+ for `pb.py` (standard library only).

## Install

1. Install BepInEx 5 into the game folder and start the game once so it creates its folders.
2. Build and install the plugin:
   ```powershell
   .\GrayBridge\build.ps1 -GameDir "D:\Games\Poly Bridge 3"
   ```
   Use `-BepInExDir` if BepInEx is not in the game folder. Paths can also come from `PB3_GAME_DIR` / `PB3_BEPINEX_DIR`, or from a `GrayBridge/local.settings.ps1` that sets `$LocalGameDir` and `$LocalBepInExDir` (git-ignored).
3. Start the game and check:
   ```
   python pb.py status
   ```

The game locks the DLL while it runs: close the game before rebuilding, or use `GrayBridge\reload.ps1`, which closes, rebuilds, restarts and waits for the API.

Settings are in `BepInEx/config/komeiji-shiki.graybridge.cfg`: `Port` (default 18766; set `PB3_PORT` for `pb.py`) and `DataDir` for screenshots and snapshots (default `BepInEx/GrayBridge`).

**Game folder with non-ASCII characters** (for example Chinese or Japanese folder names): Doorstop passes paths in the system code page, `Assembly.GetName()` then throws "Illegal byte sequence", Odin's serializer fails and saves cannot be read (UI over a blue background). Put BepInEx on an ASCII-only path, point `target_assembly` in `doorstop_config.ini` at it with an absolute path, and set `LoadDumpedAssemblies = true` in `BepInEx.cfg`.

To uninstall, set `enabled = false` in `doorstop_config.ini` or remove `BepInEx/plugins/GrayBridge.dll`.

## Usage

```
python pb.py -h                          all commands
python pb.py levels                      campaign levels with completion state
python pb.py open 231                    load a level
python pb.py level level.json            dump the level geometry and rules
python pb.py build bridge.json --clear --delay 0.1
python pb.py sim-start
python pb.py wait --top 10               wait for the result, print the most stressed edges
python pb.py shot overview               screenshot into DataDir/shots
python pb.py call /bridge                raw access to any endpoint
```

A blueprint is a JSON list of edges, or an object with any of:

```json
{
  "pillars": [{"x": 7.5, "h": 3.5}],
  "edges":   [{"m": "ROAD", "a": [0, 10], "b": [2, 10]},
              {"m": "HYDRAULICS", "a": [0, 7], "b": [3.5, 7], "scale": 1.43}],
  "splits":  [[5.25, 10]],
  "phases":  [{"phase": 1, "all": true}]
}
```

Materials use the game's names (`ROAD`, `REINFORCED_ROAD`, `WOOD`, `STEEL`, `HYDRAULICS`, `ROPE`, `CABLE`, `SPRING`). `h` is the world height of the pillar top, `scale` the piston target length (0.5–1.5), `free` the spring free length (0.5–2.0). Build order is pillars, edges, split joints, joint groups, phases.

### Mechanics worth knowing

Found while building the levels above, confirmed against the game code:

- Every joint is a pin. Anything in compression needs triangles in every bay; rope diagonals go slack when the live load flips their sign.
- Vehicles collide only with road. Wood, steel and cables pass through them. Anvils collide with road and foundations only.
- Hydraulic target ratios are rounded to whole percent. Compute geometry from the rounded value, or the piston pushes a few centimetres past the welding point.
- Pistons move at up to 1 m/s with 0.25 m/s² acceleration; a phase ends one second after every piston has stopped, and only then do vehicles start again.
- Near the end of a phase, split joints closer than 0.1 m weld together.
- If several versions of a bridge break at the same moment no matter what you add, look for a game event at that moment (a weld, a piston stop, rounding) before adding more members.

## Tests

With the game running:

```
python tests/run_all.py     foundation editing, hydraulics and sim control, springs, guard on the API's own run, HTTP rules, drawbridge regression
python tests/t_protect.py   visiting levels does not touch campaign progress; the guard releases after 60 s
```

The tests build on campaign levels 021, 022, 029 and 127 while the guard is armed, so your saves for those levels stay as they were.

## Notes

- Not affiliated with Dry Cactus. No game files are included; the build references the assemblies from your own installation.
- Sandbox and Workshop levels, copy and paste, and the trace tool are not wired up yet.

## License

[MIT](LICENSE)

---

## 中文说明

GrayBridge 是《Poly Bridge 3》（桥梁建造师 3）的 BepInEx 5 插件，在本机开一个 HTTP 接口，让脚本或大模型读取关卡、设计桥梁、搭建并运行模拟。它最初是为了让 AI 自己搭桥给人看、人随时可以接手而写的。所有放置操作都经过游戏自己的合法性校验，建造区域、预算、禁用材料和最大杆长的限制和玩家用鼠标时完全相同，不调用任何作弊函数。

成绩归属按“谁在操作”判断：接口操作期间，存档槽、自动存档、战役进度、周挑战进度、Steam 排行榜上传和成就都不会写入；玩家按下任意键或 60 秒没有接口命令后恢复。接口自己启动的模拟会一直保护到结束，所以 AI 自己跑的成绩不会用玩家的账号上传。保护不看桥是谁搭的，玩家接手 AI 搭了一半的桥，修改后或者直接按开始过关，进度、排行榜和成就都照常记录。

接口只监听 127.0.0.1，带 Origin 头的请求、Host 不是本机的请求和用 GET 调用写操作的请求一律拒绝，浏览器网页无法操控游戏。

游戏路径里有中文时，Doorstop 按系统代码页传路径，会导致 `Illegal byte sequence` 和存档读不出来。解决办法是把 BepInEx 放在纯英文路径，`doorstop_config.ini` 的 `target_assembly` 写绝对路径，并在 `BepInEx.cfg` 里设置 `LoadDumpedAssemblies = true`。安装和使用方法见上面的英文部分。
