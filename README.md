# HKRLReceiver

A Hollow Knight mod that lets a Python program control the knight over a local TCP
connection. It reads newline-delimited JSON commands and applies the requested buttons
through the game's own input layer.

This is one of three related repositories:

- [HK_RL](https://github.com/ymy676/HK_RL): environment, model, and PPO training
- [HKRLEnvV2](https://github.com/ymy676/HKRLEnvV2): writes game state as JSON Lines
- HKRLReceiver (this repository): receives actions and controls the knight

## How it works

The mod listens on one TCP port per game process. Each line is a JSON command. The receiver
validates it, discards duplicates, and acknowledges it. Valid button state is written into
`InputHandler.inputActions`, which is the same input state the hero reads. No game action
method is called directly.

Button state is level-based. A set bit holds that button until a later command clears it.
Commands with a different `instance_id` are ignored, so two game processes cannot consume
each other's input.

Input is only applied during normal gameplay: `GameState.PLAYING`, not paused, a live hero,
and `acceptingInput`. Menus are excluded, even though the UI reads the same input actions.

A `reset` command ends the current fight and loads a named boss arena. The arena is loaded
in place when possible. If the statue data has not been read yet, or the game is already
returning from a death, the receiver goes back to the Hall of Gods first.

## Protocol

One JSON object per line. Every client message carries `version`, `kind`, `instance_id`,
`client_session_id`, and `request_id`.

Example action:

```json
{"version":6,"kind":"action","instance_id":"hollow_knight_0","client_session_id":"a1b2","request_id":1,"action":[0,1,0,0,0,0,0,0,0]}
```

The action vector has nine slots in this order: `left`, `right`, `up`, `down`, `jump`,
`dash`, `attack`, `spell`, `noop`. The `noop` bit masks the rest: when it is set, no button
is held.

Example reset:

```json
{"version":6,"kind":"reset","instance_id":"hollow_knight_0","client_session_id":"a1b2","request_id":2,"scene":"GG_Hornet_1","level":0}
```

Acknowledgements report `received`, `accepted`, `progress`, `completed`, `rejected`,
`cancelled`, or `error`. A normal reset reports `releasing` then `entering`, and completes
with `detail: "fight_live"`. The return road reports `releasing`, `abandoning`,
`workshop_ready`, `entering`.

The Python reference implementation is `hk_rl_env/action/protocol.py` in the HK_RL
repository.

## Requirements

- .NET SDK 8 or newer (built and tested with .NET 10)
- Hollow Knight 1.5.78.11833 and its managed assemblies
- The game's Modding API, which ships in `Assembly-CSharp.dll` on this install

The mod uses MonoMod hooks and the Modding API. It does not use BepInEx or Harmony.

## Build

```powershell
dotnet build HKRLReceiver.slnx -c Release
```

The game path defaults to:

```
E:\Games\Hollow Knight V 1.5.78.11833\hollow_knight\Hollow Knight\Hollow Knight_Data\Managed
```

Override it if the game is elsewhere:

```powershell
dotnet build src/HKRLReceiver/HKRLReceiver.csproj -c Release -p:HKRefs="D:\...\Hollow Knight_Data\Managed"
```

## Install

Copy these files into `Hollow Knight_Data\Managed\Mods\HKRLReceiver\`:

- `HKRLReceiver.dll`
- `HKRLReceiver.Core.dll`
- `HKRLReceiver.json`

Start from `HKRLReceiver.example.json`:

```json
{
  "instance_id": "hollow_knight_0",
  "host": "127.0.0.1",
  "port": 8765,
  "enabled": true
}
```

`instance_id` must match the Python instance id. `host:port` must match its
`action_endpoint`. The launch script chooses the port; 8765 is the value used by
`configs/live_example.yaml` in HK_RL.

Optional settings:

| key | meaning |
|---|---|
| `time_scale` | gameplay speed multiplier; 1 by default, 3 for headless instances |
| `save_slot` | save slot to load (0 = `user.dat`, 1..4 = `userN.dat`) |
| `auto_load_save` | load that slot from the title screen without input |
| `statue_catalog_file_name` | per-instance boss scene catalogue |
| `receiver_diagnostics_file_name` | per-instance log |
| `state_directory` | absolute directory for those files |

## Multiple game processes

Set `HKRL_INSTANCE_CONFIG` to a JSON file before launching each process:

```
HKRL_INSTANCE_CONFIG=C:\run\instances\instance_002.json
```

The same file is read by HKRLEnvV2. Each side uses the keys it knows and ignores the rest.

Unity refuses to start a second process from the same executable path. On Windows, launch
extra processes through a directory junction. `scripts/launch_live_instances.py` in HK_RL
does this.

## Layout

```
src/HKRLReceiver.Core/   protocol, validation, de-duplication, socket server; no Unity dependency
src/HKRLReceiver/        plugin: Modding API entry point, MonoMod hook, input sink, reset sequence
```

## Status

Live-verified: mod loading, movement, jump, attack, level-based release, and the fight reset
(both the direct reload and the return road after a death).

Implemented but not re-verified live: spell input through `quickCast`, refusal of actions
during a reset, and a rendered (non-headless) arena reset.

The unit test projects used during development are not included in this repository.
