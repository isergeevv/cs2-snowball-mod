# CS2 Snowball

A CounterStrikeSharp plugin for round-based snowball elimination in Counter-Strike 2.

- Players carry an HE-based snowball with native infinite ammo, with no firearms or knife.
- Each enemy hit deals 50 damage by default; two hits eliminate a player at 100 HP.
- The last team alive wins. Eliminated players wait for the next round; timeouts are draws.
- Bombs, hostage objectives, buying, and friendly fire are disabled by default.
- Impacts produce a short snow/dust burst and a quiet impact sound.
- The Workshop asset pack supplies the held snowball, snowball HUD icon, and silent grenade-handling events.

Hold and release **Mouse 1** for a long throw, **Mouse 2** for an underhand throw, or **both buttons** for a medium throw. The same grenade stays in the inventory after each throw; the plugin does not remove and give another one. Native grenade animations determine when the next throw can begin. The HE fuse and blast damage are disabled: only direct snowball hits deal damage.

Throw instructions stay in this README; the plugin does not post automatic chat tips on spawn or at round start. Grenade radio is disabled by the mode.

The plugin works independently of map names and coordinates. Use a map with normal T/CT spawn points and standard round rules. Maps with their own scripted game modes may conflict. The current server uses Valve's official Cobblestone (`de_cbble`); earlier client testing used [Cobblestone Christmas](https://steamcommunity.com/sharedfiles/filedetails/?id=3367620187). Every Workshop map has not been tested.

## Requirements

- A working CS2 dedicated server.
- Metamod:Source and **CounterStrikeSharp API 379 or newer**, with a runtime capable of loading this `net10.0` plugin. Follow the [CounterStrikeSharp installation guide](https://docs.cssharp.dev/docs/guides/getting-started.html); use its `with-runtime` package for a fresh installation.
- The [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) on the machine used to build the plugin.
- [MultiAddonManager](https://github.com/Source2ZE/MultiAddonManager#installation) on the server for automatic delivery of the custom assets.

Snowball 1.5.0 was tested with CounterStrikeSharp 1.0.380, MultiAddonManager 1.7.4, and CS2 build 14201. CS2 updates can require corresponding framework updates. Use the API files from the CounterStrikeSharp installation you will run on the server.

This repository contains plugin source, mod configuration, and build metadata. Build output, asset binaries, deployment scripts, credentials, and server installations are not included. The assets are distributed through Workshop.

## Build from source

Clone the repository:

```sh
git clone https://github.com/isergeevv/cs2-snowball-mod.git
cd cs2-snowball-mod
```

Locate the `addons/counterstrikesharp/api` directory in an installed or extracted CounterStrikeSharp package. It must contain `CounterStrikeSharp.API.dll` and `Microsoft.Extensions.Logging.Abstractions.dll`.

Run this command from the repository root, replacing the API path with an absolute path on your build machine:

```sh
dotnet publish src/Snowball.Plugin/Snowball.Plugin.csproj -c Release "-p:CssApiPath=/absolute/path/to/counterstrikesharp/api" -o build/Snowball
```

On Windows, the same command accepts a path such as `"-p:CssApiPath=C:/CS2/game/csgo/addons/counterstrikesharp/api"`. The output includes `Snowball.dll`, `Snowball.deps.json`, and debug symbols. Keep the generated plugin files together when installing them.

## Install on the server

All paths below are relative to the server's **`game/csgo`** directory unless stated otherwise. Stop the server before copying plugin files or changing its startup configuration.

### 1. Install the plugin and gameplay settings

Copy the contents of `build/Snowball/` to:

```text
addons/counterstrikesharp/plugins/Snowball/
```

The DLL must be at `addons/counterstrikesharp/plugins/Snowball/Snowball.dll`, without another nested `Snowball` folder.

Copy [config/snowball_server.cfg](config/snowball_server.cfg) to `cfg/snowball_server.cfg`. Add this line to `cfg/server.cfg` so the settings are applied when maps load:

```cfg
exec snowball_server.cfg
```

The supplied configuration sets the hostname to `CS2 Snowball Fight`, disables bots by default, and sets 24 rounds with a three-second freeze period. Edit those settings for your server. Use Snowball as the only gameplay mode; inventory, respawn, objective, or round-management plugins can overwrite its behavior.

### 2. Enable the snowball assets

Install the MultiAddonManager package for your server OS into `game/csgo`, following its [installation instructions](https://github.com/Source2ZE/MultiAddonManager#installation).

Copy [config/snowball_assets.cfg.example](config/snowball_assets.cfg.example) to `cfg/multiaddonmanager/multiaddonmanager.cfg`. The template starts with delivery disabled. Set its first two cvars to:

```cfg
mm_extra_addons "3847728088"
mm_client_extra_addons ""
```

Leave the remaining template settings in place. Append this line to your installed `cfg/snowball_server.cfg`:

```cfg
exec multiaddonmanager/multiaddonmanager.cfg
```

[Snowball — Server Assets, item 3847728088](https://steamcommunity.com/sharedfiles/filedetails/?id=3847728088) is an **unlisted asset pack**, separate from the playable map. `mm_extra_addons` makes the pack available to both server and clients. MultiAddonManager may reload the current map after a download to register its resources.

The approved HE revision for 1.5.0 is 60,145 bytes with SHA-256 `27dd0e24d52d4834ad048cd823cd6b2e37c453e3001b6212c6c75eb4783f1465`. The server's Workshop download was verified against this hash.

Select the playable map through your normal server startup settings. For the tested competitive-mode setup, append these arguments to your existing dedicated-server launch command:

```text
+game_type 0 +game_mode 1 +map de_cbble +exec snowball_server.cfg
```

For another official map, replace `de_cbble` with its map name. For a Workshop map, replace `+map de_cbble` with `+host_workshop_map <workshop_id>`; Cobblestone Christmas uses ID `3367620187`. Keep `3847728088` in the asset-loader configuration. Preserve your server's existing port and authentication settings.

### 3. Configure the plugin

Start the server once, wait for the Workshop download/mount and plugin load, then stop it. CounterStrikeSharp creates:

```text
addons/counterstrikesharp/configs/plugins/Snowball/Snowball.json
```

Merge these values into that generated file, preserving any generated version field and other settings:

```json
{
  "Damage": 50,
  "Health": 100,
  "Radius": 3,
  "Lifetime": 5,
  "RoundSeconds": 120,
  "FriendlyFire": false,
  "MaximumProjectiles": 128,
  "HeldSnowball": true,
  "HeldModel": "models/snowball/weapon_snowball.vmdl",
  "HeldModelScale": 1.0,
  "HeldAttachmentMode": 0,
  "HeldAttachmentScale": 1.0,
  "ImpactVolume": 0.3,
  "CustomHandlingSounds": true
}
```

The generated defaults use a stock model and set `CustomHandlingSounds` to `false`. The settings above select the tested custom hand model and handling-sound replacements. They require the Workshop pack to be mounted on both server and client.

Restart the server after saving. A full restart loads the configuration and registers models, particles, and sounds before players join. Loading the plugin midway through a map requires a map reload before play.

### 4. Join and verify

Join from a normal CS2 client. Accept the **Download** prompt for the Snowball asset pack on first connection. No manual subscription or private addon launch is needed. If the confirmation times out, fully quit CS2, relaunch, reconnect, and accept the prompt promptly.

In the **server console**, run:

```text
meta list
css_plugins list
mm_extra_addons
mm_print_searchpaths
css_snowball_status
css_snowball_selftest
mp_give_player_c4
mp_respawn_on_death_t
mp_respawn_on_death_ct
sv_infinite_ammo
```

Check that CounterStrikeSharp and MultiAddonManager are loaded, Snowball reports `ready=True` and `resources=True`, and the asset list contains `3847728088`. With a player alive, the self-test should show only `weapon_hegrenade`, the custom snowball model, and `objectives=True`/`bombTargetsDisabled=True` (both mean objectives are disabled). C4 and both respawn cvars should be false; `sv_infinite_ammo` should be `1`.

Throw repeatedly with each mouse button. The held snowball should redraw automatically, with a brief particle burst on contact. Within the same life, check that `weaponHandle` stays unchanged and `ammo=1`, while `releases` and `throws` increase without additional `weaponsGiven`. Effect `failures` should remain zero. With default settings, two direct enemy hits should reduce health from 100 to 50 to 0, and the eliminated player should wait for the next round.

## Configuration reference

Gameplay values are read from `Snowball.json`. Invalid values prevent configuration from loading; use the ranges below. Restart after editing.

| Setting | Generated default | Meaning and accepted range |
| --- | --- | --- |
| `Damage` | `50` | Damage per enemy hit; integer 1–500. |
| `Health` | `100` | Health at spawn/round start; integer 1–500. |
| `RoundSeconds` | `120` | Live round duration before a draw; integer 15–1800. |
| `FriendlyFire` | `false` | Whether snowballs can damage teammates. |
| `Radius` | `3` | Projectile visual radius in game units; 1–8. Native grenade physics/collision remain in use. |
| `Lifetime` | `5` | Maximum projectile lifetime in seconds; 0.5–15. Contact consumes it sooner. |
| `MaximumProjectiles` | `128` | Maximum tracked projectiles; integer 1–512. |
| `ImpactVolume` | `0.3` | Impact sound volume; 0–1. Set to 0 to mute impacts. |
| `CustomHandlingSounds` | `false` | Register the Workshop sound-event overrides. Set to `true` with the asset pack installed. |
| `HeldSnowball` | `true` | Apply the configured held model. |
| `HeldModel` | `models/props/cs_office/snowman_head.vmdl` | A mounted, precached `models/... .vmdl` path. Use `models/snowball/weapon_snowball.vmdl` for the Workshop model. |
| `HeldModelScale` | `0.22` | Held weapon model scale; 0.05–2. Use `1.0` for the Workshop model. |
| `HeldAttachmentMode` | `1` | Optional extra prop: 0 = disabled, 1 = weapon root, 2 = pawn right hand, 3 = pawn weapon attachment. Use `0` for the Workshop model. |
| `HeldAttachmentScale` | `0.22` | Extra prop scale; 0.05–2. Unused when attachment mode is 0. |
| `HeldOffsetX`, `HeldOffsetY`, `HeldOffsetZ` | `0` | Extra prop offsets in game units; each −64 to 64. Unused when attachment mode is 0. |

Use `cfg/snowball_server.cfg` for hostname, bot count, warmup, freeze time, and match length. The plugin reapplies its snowball-only inventory, objective restrictions, respawn rules, friendly-fire setting, and round timer. Configure friendly fire and round duration in JSON so the values agree with the mode.

The custom held model has a nominal radius of 1.6 game units at scale 1. Thrown projectiles use CS2's stock snow model. The HUD icon is replaced, but its text label remains **HE Grenade** because the mode uses a native HE carrier. The sound pack also silences selected shared grenade/gear handling events while mounted; impact sounds remain enabled.

## Diagnostics and troubleshooting

`css_snowball_status` is readable by players. All other Snowball diagnostics require the server console or a player with `@css/root` permission.

| Command | Purpose |
| --- | --- |
| `css_snowball_status` | Read readiness, infinite-ammo state, throw/release and weapon-grant counters, effect failures, and latest hit/death. |
| `css_snowball_selftest` | Check inventories, model spawning, ground traces, and disabled objectives. Requires an alive player for the model/trace checks. |
| `css_snowball_impacttest <aliveSlot>` | Show one impact effect in front of that player after two seconds. |
| `css_snowball_testlane <attackerBotSlot> <targetBotSlot>` | Position two bots for a controlled contact test. |
| `css_snowball_probe <attackerBotSlot> <targetBotSlot> [1..2]` | Test one or two native projectile hits between living bots. |
| `css_snowball_hand <0..3> [x y z [scale]]` | Temporarily test extra hand-attachment settings. |
| `css_snowball_scale <scale>` | Temporarily change held model scale without changing projectile physics. |

- **Build cannot find the API:** point `CssApiPath` at the directory containing both required DLLs, using an absolute path.
- **`meta` or `css_plugins` is unknown:** check the framework installation and restart. Follow the [CounterStrikeSharp troubleshooting guide](https://docs.cssharp.dev/docs/guides/getting-started.html#troubleshooting).
- **`resources=False`:** restart with Snowball installed, or reload the current map after a plugin reload.
- **Invisible, stock, or oversized held model / wrong HUD icon:** check the Workshop download and mounted search paths, then verify the custom `HeldModel`, scale `1.0`, and attachment mode `0`. After an asset update, fully quit and relaunch CS2 before reconnecting so cached assets can refresh. Restart the server if its configuration changed.
- **HE audio or grenade radio remains:** verify `CustomHandlingSounds=true`, the updated pack mounted on both sides, and `sv_ignoregrenaderadio 1`. The loader must mount the pack on the server as well as the client. Fully quit and relaunch CS2 after updating the pack if old handling sounds persist.
- **Infinite ammo or elimination behaves incorrectly:** check for conflicting gameplay plugins and confirm `sv_infinite_ammo 1`. Snowball maintains this setting during play, including after an operator disables cheats. It also disables respawns and removes weapons other than its HE carrier.
- **No bots appear:** the supplied configuration sets `bot_quota 0`. Add bots through the server console when needed for testing.

## Updating

Stop the server, publish the new source against the server's CounterStrikeSharp API, and replace the files in `addons/counterstrikesharp/plugins/Snowball/`. Preserve your installed `Snowball.json`, server settings, and MultiAddonManager configuration. Restart and repeat the verification commands above.

When upgrading from 1.4.x, replace `cfg/snowball_server.cfg` or add `sv_infinite_ammo 1`, remove the obsolete `RefillDelay` JSON setting, and update the asset pack on both server and client. Version 1.5.0 uses an HE-compatible hand skeleton, HUD icon alias, and silent HE handling events.

Version 1.5.0 was checked on Cobblestone Christmas with native bot damage/elimination tests and real client overhand, underhand, and medium throws. Verification covered 50-damage hits, HE kill attribution, round transitions, no C4, retention of the same weapon and ammo across throws, hand/HUD rendering, impact effects, and suppression of the HE fuse. The engine's sound history confirmed silent HE handling and preserved snow impact audio.

After Workshop approval, the server and normal client downloaded the exact HE asset revision and the server switched to official `de_cbble`. Server-side bot damage/elimination, no-C4, effect cleanup, and infinite-ammo setting checks passed there too. The normal client displayed the held snowball and HUD icon; the player confirmed that the HUD icon and handling sounds worked after relaunching CS2. Live server diagnostics also recorded repeated native releases and redraws.
