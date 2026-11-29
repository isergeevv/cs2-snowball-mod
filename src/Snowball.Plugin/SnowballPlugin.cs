using System.Drawing;
using System.Globalization;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes;
using CounterStrikeSharp.API.Modules.Admin;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Entities.Constants;
using CounterStrikeSharp.API.Modules.Memory;
using CounterStrikeSharp.API.Modules.Utils;
using Microsoft.Extensions.Logging;
using Vec3 = System.Numerics.Vector3;
using Vector = CounterStrikeSharp.API.Modules.Utils.Vector;

namespace Snowball;

[MinimumApiVersion(379)]
public sealed partial class SnowballPlugin : BasePlugin, IPluginConfig<SnowballConfig>
{
    public override string ModuleName => "Snowball";
    public override string ModuleVersion => "1.4.5";
    public override string ModuleAuthor => "Snowball";
    public override string ModuleDescription => "Map-independent snowball team elimination with stock CS2 resources.";
    public SnowballConfig Config { get; set; } = new();
    public const string SnowModel = "models/props/cs_office/snowman_head.vmdl";
    private const string DynamicSpawnModel = "characters/models/ctm_sas/ctm_sas.vmdl";

    private sealed class PlayerState(uint pawn)
    {
        public uint Pawn = pawn;
        public double RefillAt;
        public bool RefillPending;
        public uint SpentWeapon;
        public int RefillSequence;
        public CBaseModelEntity? Held;
        public uint HeldWeapon;
        public int HeldRevision = -1;
        public string HandStatus = "none";
    }
    private sealed class NativeSnowball(CDecoyProjectile entity, double expires)
    {
        public readonly CDecoyProjectile Entity = entity;
        public readonly uint Raw = entity.EntityHandle.Raw;
        public readonly double Expires = expires;
        public CCSPlayerController? Owner;
        public uint Pawn;
        public int Team;
        public bool Initialized, Consumed, ImpactPlayed;
        public int VictimSlot = -1, HealthBefore;
    }
    private readonly Dictionary<int, PlayerState> _players = [];
    private readonly Dictionary<uint, NativeSnowball> _balls = [];
    private readonly HashSet<CBaseModelEntity> _diagnosticVisuals = [];
    private sealed record ProbeFreeze(CCSPlayerPawn Pawn, MoveType_t Move, MoveType_t Actual, double Until);
    private readonly Dictionary<uint, ProbeFreeze> _probeFreezes = [];
    private readonly Dictionary<uint, (CBasePlayerWeapon Weapon, string Model, float Scale, RenderMode_t Mode, ulong? Mesh)> _weaponModels = [];
    private readonly Dictionary<string, (string Old, string Applied)> _cvars = [];
    private readonly Dictionary<uint, (CBombTarget Target, bool Disabled)> _bombTargets = [];
    private readonly TraceOptions _trace = new() { InteractsWith = Masks.Shot | Contents.PlayerClip };
    private CCSGameRules? _rules;
    private (bool BombTarget, bool BombZone, bool Rescue)? _originalObjectives;
    private bool _ready, _live, _unloaded, _resourcesRegistered;
    private int _epoch, _round, _throws, _hits, _walls, _friendlyBlocks;
    private int _refillRequests, _ammoRefills, _refillReplacements;
    private double _deadline, _nextHousekeeping;
    private string _lastHit = "none", _lastDeath = "none", _lastSelfTest = "not run";

    public void OnConfigParsed(SnowballConfig config) { config.Validate(); Config = config; }

    public override void Load(bool hotReload)
    {
        RegisterListener<Listeners.OnServerPrecacheResources>(manifest =>
        {
            manifest.AddResource(SnowModel);
            if (Config.HeldModel != SnowModel) manifest.AddResource(Config.HeldModel);
            manifest.AddResource(DynamicSpawnModel);
            manifest.AddResource("soundevents/game_sounds_weapons.vsndevts");
            if (Config.CustomHandlingSounds) manifest.AddResource("soundevents/snowball.vsndevts");
            manifest.AddResource(ImpactParticle);
            _resourcesRegistered = true;
        });
        RegisterListener<Listeners.OnMapStart>(_ =>
        {
            Reset(false); _rules = null; _originalObjectives = null; _bombTargets.Clear();
            Defer(InitializeMap);
        });
        RegisterListener<Listeners.OnMapEnd>(() =>
        {
            Reset(false); _rules = null; _originalObjectives = null; _bombTargets.Clear(); _resourcesRegistered = false;
        });
        RegisterListener<Listeners.OnTick>(Tick);
        InstallSnowballSounds();
        RegisterListener<Listeners.OnEntitySpawned>(OnEntitySpawned);
        RegisterListener<Listeners.OnClientDisconnect>(slot => Forget(slot));
        RegisterListener<Listeners.OnPlayerTakeDamagePre>(BeforeDamage);
        RegisterListener<Listeners.OnPlayerTakeDamagePost>((pawn, info, _) =>
        {
            if (info.Inflictor.Value is { IsValid: true } inflictor && _balls.TryGetValue(inflictor.EntityHandle.Raw, out var ball) && ball.VictimSlot >= 0)
                _lastHit = $"attacker={ball.Owner?.Slot} victim={ball.VictimSlot} health={ball.HealthBefore}->{pawn.Health}";
        });
        RegisterEventHandler<EventGrenadeThrown>((e, _) =>
        {
            if (_ready && e.Weapon is "decoy" or "weapon_decoy" && e.Userid is { IsValid: true } p) QueueRefill(p);
            return HookResult.Continue;
        });
        RegisterEventHandler<EventRoundStart>((_, _) =>
        {
            _round++; _live = false; ClearBalls(); ClearHeld(); ClearImpactEffects(true); RestoreWeapons(); RestoreProbeFreezes(true); _players.Clear();
            Defer(() => { InitializeMap(); foreach (var p in Players()) Equip(p, true); });
            return HookResult.Continue;
        });
        RegisterEventHandler<EventRoundFreezeEnd>((_, _) =>
        {
            _live = true; _deadline = Server.CurrentTime + Config.RoundSeconds;
            Server.PrintToChatAll($" [Snowball] MOUSE1: long throw. MOUSE2: underhand. {Config.Damage} damage per hit. Eliminate the other team!");
            return HookResult.Continue;
        });
        RegisterEventHandler<EventRoundEnd>((_, _) => { _live = false; ClearBalls(); return HookResult.Continue; });
        RegisterEventHandler<EventPlayerSpawn>((e, _) =>
        {
            if (e.Userid is { IsValid: true } p)
            {
                var pawn = p.PlayerPawn.Raw;
                Defer(() => { if (p.IsValid && p.PlayerPawn.Raw == pawn) Equip(p, true); });
            }
            return HookResult.Continue;
        });
        RegisterEventHandler<EventPlayerTeam>((e, _) => { if (e.Userid is { IsValid: true } p) Forget(p.Slot); return HookResult.Continue; });
        RegisterEventHandler<EventPlayerDeath>((e, _) =>
        {
            _lastDeath = $"victim={e.Userid?.Slot} attacker={e.Attacker?.Slot} weapon={e.Weapon}";
            if (e.Userid is { IsValid: true } p && _players.Remove(p.Slot, out var state)) Remove(state.Held);
            return HookResult.Continue;
        });
        AddCommand("css_snowball_status", "Show Snowball runtime state.", (_, command) => command.ReplyToCommand(Status()));
        AddCommand("css_snowball_probe", "Admin: css_snowball_probe <attacker bot slot> <target bot slot> [1..2 native throws]", Probe);
        AddCommand("css_snowball_selftest", "Admin: validate Snowball resource/trace state.", SelfTest);
        AddCommand("css_snowball_impacttest", "Admin: show one impact puff in front of an alive slot after two seconds.", ImpactTest);
        AddCommand("css_snowball_testlane", "Admin: position two bots in a clear local throw lane.", TestLane);
        AddCommand("css_snowball_hand", "Admin: hand attachment test: mode0..3 [x y z [scale]].", HandCommand);
        AddCommand("css_snowball_scale", "Admin: set held weapon model scale without changing projectile physics.", HandScaleCommand);
        AddCommandListener("drop", (_, _) => _ready ? HookResult.Handled : HookResult.Continue);
        if (hotReload)
        {
            Logger.LogWarning("Snowball loaded mid-map; reload the current map before play so its stock model is in the resource manifest.");
            Defer(InitializeMap);
        }
        Logger.LogInformation("Snowball loaded. Stock model={Model}; no Workshop assets or other gameplay plugins required.", SnowModel);
    }

    private void Defer(Action action)
    {
        var epoch = _epoch;
        Server.NextFrame(() => { if (!_unloaded && epoch == _epoch) action(); });
    }
    private static IEnumerable<CCSPlayerController> Players() => Utilities.GetPlayers().Where(p => p.IsValid && !p.IsHLTV && p.TeamNum is 2 or 3);
    private static Vec3 Copy(Vector v) => new(v.X, v.Y, v.Z);
    private static Vector Native(Vec3 v) => new(v.X, v.Y, v.Z);
    private static Vec3 Eye(CCSPlayerPawn pawn) => Copy(pawn.AbsOrigin!) + new Vec3(pawn.ViewOffset.X, pawn.ViewOffset.Y, pawn.ViewOffset.Z);

    private void InitializeMap()
    {
        _rules = Utilities.FindAllEntitiesByDesignerName<CCSGameRulesProxy>("cs_gamerules").FirstOrDefault()?.GameRules;
        if (_rules == null) { Logger.LogWarning("Snowball is waiting for game rules."); return; }
        _originalObjectives ??= (_rules.MapHasBombTarget, _rules.MapHasBombZone, _rules.MapHasRescueZone);
        ApplySettings(); DisableObjectives();
        _ready = true;
        foreach (var entity in Utilities.GetAllEntities().Where(e => e.IsValid && e.DesignerName.StartsWith("weapon_", StringComparison.Ordinal) && e.DesignerName != "weapon_decoy").ToArray()) Remove(entity);
        if (!_rules.FreezePeriod && _rules.RoundWinStatus == 0) { _live = true; _deadline = Server.CurrentTime + Config.RoundSeconds; }
        Logger.LogInformation("Snowball ready on {Map}: stock resources={Precached}; round seconds={Seconds}", Server.MapName, _resourcesRegistered, Config.RoundSeconds);
    }

    private void ApplySettings()
    {
        // Keep the selected map across matches; operators may still change maps explicitly.
        SetCvar("mp_endmatch_votenextmap", "0");
        SetCvar("mp_match_end_changelevel", "0");
        SetCvar("mp_match_end_restart", "1");
        SetCvar("mp_ignore_round_win_conditions", "0");
        SetCvar("mp_respawn_on_death_t", "0"); SetCvar("mp_respawn_on_death_ct", "0");
        SetCvar("mp_give_player_c4", "0"); SetCvar("mp_buytime", "0"); SetCvar("mp_buy_anywhere", "0");
        SetCvar("mp_death_drop_gun", "0"); SetCvar("mp_death_drop_grenade", "0"); SetCvar("mp_death_drop_c4", "0");
        SetCvar("mp_weapons_allow_map_placed", "0"); SetCvar("mp_death_drop_defuser", "0"); SetCvar("mp_defuser_allocation", "0");
        SetCvar("mp_t_default_primary", ""); SetCvar("mp_ct_default_primary", "");
        SetCvar("mp_t_default_secondary", ""); SetCvar("mp_ct_default_secondary", "");
        SetCvar("mp_t_default_melee", ""); SetCvar("mp_ct_default_melee", "");
        SetCvar("sv_ignoregrenaderadio", "1");
        SetCvar("mp_t_default_grenades", ""); SetCvar("mp_ct_default_grenades", "");
        SetCvar("mp_free_armor", "0"); SetCvar("mp_friendlyfire", Config.FriendlyFire ? "1" : "0");
        // The plugin owns timeout draws. Give the native timer a one-second margin.
        var minutes = ((Config.RoundSeconds + 1) / 60f).ToString(CultureInfo.InvariantCulture);
        SetCvar("mp_roundtime", minutes); SetCvar("mp_roundtime_defuse", minutes); SetCvar("mp_roundtime_hostage", minutes);
    }

#pragma warning disable CS0618 // String access preserves the exact native ConVar type for snapshot/restore.
    private void SetCvar(string name, string value)
    {
        var cvar = ConVar.Find(name);
        if (cvar == null) return;
        var original = _cvars.TryGetValue(name, out var snapshot) ? snapshot.Old : cvar.StringValue;
        cvar.StringValue = value;
        _cvars[name] = (original, cvar.StringValue);
    }
#pragma warning restore CS0618

    private void DisableObjectives()
    {
        if (_rules != null)
        {
            _rules.MapHasBombTarget = false; _rules.MapHasBombZone = false; _rules.MapHasRescueZone = false;
            // A planted bomb removed during hot reload must not keep native elimination waiting for detonation.
            _rules.BombPlanted = false; _rules.BombDropped = false;
        }
        foreach (var target in Utilities.FindAllEntitiesByDesignerName<CBombTarget>("func_bomb_target"))
        {
            if (!target.IsValid) continue;
            _bombTargets.TryAdd(target.EntityHandle.Raw, (target, target.Disabled));
            target.Disabled = true;
        }
        foreach (var name in new[] { "hostage_entity", "weapon_c4", "planted_c4" })
            foreach (var entity in Utilities.FindAllEntitiesByDesignerName<CBaseEntity>(name).ToArray()) Remove(entity);
    }

    private void OnEntitySpawned(CEntityInstance entity)
    {
        if (!_ready || !entity.IsValid) return;
        var name = entity.DesignerName;
        if (name == "func_bomb_target") { Defer(DisableObjectives); return; }
        if (name == "decoy_projectile")
        {
            var raw = entity.EntityHandle.Raw;
            var ball = new NativeSnowball(entity.As<CDecoyProjectile>(), Server.CurrentTime + Config.Lifetime);
            _balls[raw] = ball;
            _throws++;
            // Track immediately so point-blank contact damage cannot escape conversion.
            Defer(() => { if (_balls.TryGetValue(raw, out var current) && ReferenceEquals(ball, current)) InitializeProjectile(ball); });
            return;
        }
        if (name is "hostage_entity" or "planted_c4" || (name.StartsWith("weapon_", StringComparison.Ordinal) && name != "weapon_decoy"))
        {
            var raw = entity.EntityHandle.Raw;
            Defer(() => { if (entity.IsValid && entity.EntityHandle.Raw == raw) entity.Remove(); });
        }
    }

    private void Equip(CCSPlayerController player, bool resetHealth)
    {
        if (!_ready || !player.IsValid || !player.PawnIsAlive || player.TeamNum is not (2 or 3) || player.PlayerPawn.Value is not { IsValid: true } pawn) return;
        if (_players.TryGetValue(player.Slot, out var previous) && previous.Pawn != pawn.EntityHandle.Raw) { Remove(previous.Held); _players.Remove(player.Slot); }
        if (!_players.TryGetValue(player.Slot, out var state)) _players[player.Slot] = state = new(pawn.EntityHandle.Raw);
        var weapons = pawn.WeaponServices?.MyWeapons.Select(h => h.Value).Where(w => w is { IsValid: true }).ToArray() ?? [];
        foreach (var weapon in weapons)
            if (weapon!.DesignerName != "weapon_decoy") weapon.Remove();
        if (!weapons.Any(w => w is { IsValid: true, DesignerName: "weapon_decoy" }) && Server.CurrentTime >= state.RefillAt)
        {
            var grenade = player.GiveNamedItem<CBaseCSGrenade>("weapon_decoy");
            if (grenade is { IsValid: true })
            {
                // The inventory snapshot above excludes this new carrier. Set
                // its model before initial replication creates the client HUD model.
                if (Config.HeldSnowball && _resourcesRegistered) ApplySnowballModel(grenade);
                if (pawn.WeaponServices is { } services && services.ActiveWeapon.Value is not { IsValid: true })
                    services.ActiveWeapon.Raw = grenade.EntityHandle.Raw;
                var epoch = _epoch;
                var raw = grenade.EntityHandle.Raw;
                var pawnRaw = pawn.EntityHandle.Raw;
                Server.RunOnTick(Server.TickCount + 4, () =>
                {
                    if (_unloaded || epoch != _epoch || !Config.HeldSnowball || !_resourcesRegistered ||
                        !player.IsValid || !player.PawnIsAlive || player.PlayerPawn.Raw != pawnRaw ||
                        !grenade.IsValid || grenade.EntityHandle.Raw != raw ||
                        pawn.WeaponServices?.ActiveWeapon.Raw != raw) return;
                    ApplySnowballModel(grenade);
                    NotifyWeaponMesh(grenade);
                });
            }
        }
        foreach (var grenade in weapons.Where(w => w is { IsValid: true, DesignerName: "weapon_decoy" }).Select(w => w!.As<CBaseCSGrenade>()))
        {
            if (resetHealth || (!state.RefillPending && grenade.ThrowTime <= 0 && !grenade.PinPulled && Ammo(pawn, grenade) <= 0)) RefillAmmo(pawn, grenade);
            if (Config.HeldSnowball && _resourcesRegistered) ApplySnowballModel(grenade);
        }
        if (resetHealth)
        {
            pawn.Health = Config.Health; pawn.MaxHealth = Config.Health; pawn.ArmorValue = 0;
            Utilities.SetStateChanged(pawn, "CBaseEntity", "m_iHealth");
            Utilities.SetStateChanged(pawn, "CCSPlayerPawn", "m_ArmorValue");
            if (!player.IsBot) player.PrintToChat(" [Snowball] MOUSE1 long throw, MOUSE2 underhand, both for medium. Release to throw; snowballs refill automatically.");
        }
        // Any optional held visual is engine-parented, never teleported at the eye.
    }

    private CBaseModelEntity CreateVisual(Vec3 position)
    {
        var visual = Utilities.CreateEntityByName<CDynamicProp>("prop_dynamic_override") ?? throw new InvalidOperationException("Could not create snowball prop.");
        try
        {
            visual.IsOverrideProp = true; visual.CreateNonSolid = true; visual.CreateNavObstacle = false;
            using var keys = new CEntityKeyValues();
            // The snow model carries physics propdata; CS2 deletes dynamic props spawned
            // directly with it, even for prop_dynamic_override. Spawn a valid dynamic
            // model first and replace it synchronously before the entity is networked.
            keys.SetString("model", DynamicSpawnModel); keys.SetInt("solid", 0);
            keys.SetBool("OverrideProp", true); keys.SetBool("disableshadows", true);
            visual.DispatchSpawn(keys); visual.SetModel(SnowModel);
            visual.Teleport(Native(position), new QAngle(), new Vector());
            visual.Collision.SolidType = SolidType_t.SOLID_NONE;
            visual.Collision.CollisionAttribute.InteractsAs = 0;
            visual.Collision.CollisionAttribute.InteractsWith = 0;
            visual.RenderMode = RenderMode_t.kRenderTransAlpha;
            visual.AcceptInput("SetScale", value: (Config.Radius / 7.585433f).ToString(CultureInfo.InvariantCulture));
            return visual;
        }
        catch { Remove(visual); throw; }
    }

    private static int Ammo(CCSPlayerPawn pawn, CBaseCSGrenade grenade)
    {
        var index = grenade.VData?.PrimaryAmmoType;
        return index is { } ammoIndex && pawn.WeaponServices is { } services && ammoIndex < services.Ammo.Length ? services.Ammo[ammoIndex] : 0;
    }

    private bool RefillAmmo(CCSPlayerPawn pawn, CBaseCSGrenade grenade)
    {
        var index = grenade.VData?.PrimaryAmmoType;
        if (index is not { } ammoIndex || pawn.WeaponServices is not { } services || ammoIndex >= services.Ammo.Length || services.Ammo[ammoIndex] > 0) return false;
        services.Ammo[ammoIndex] = 1;
        NativeAPI.SchemaNetworkStateChanged(services.__m_pChainEntity.Handle,
            (uint)Schema.GetSchemaOffset("CPlayer_WeaponServices", "m_iAmmo"), ammoIndex, uint.MaxValue);
        grenade.Redraw = true;
        Utilities.SetStateChanged(grenade, "CBaseCSGrenade", "m_bRedraw");
        _ammoRefills++;
        return true;
    }

    private void QueueRefill(CCSPlayerController player)
    {
        if (!player.PawnIsAlive || player.PlayerPawn.Value is not { IsValid: true } pawn || !_players.TryGetValue(player.Slot, out var state)) return;
        var active = pawn.WeaponServices?.ActiveWeapon.Value;
        state.SpentWeapon = active is { IsValid: true, DesignerName: "weapon_decoy" } ? active.EntityHandle.Raw : 0;
        state.RefillAt = Server.CurrentTime + Config.RefillDelay;
        state.RefillPending = true;
        var sequence = ++state.RefillSequence;
        var epoch = _epoch;
        _refillRequests++;
        bool Valid() => !_unloaded && epoch == _epoch && player.IsValid && player.PawnIsAlive && player.PlayerPawn.Raw == state.Pawn &&
            _players.TryGetValue(player.Slot, out var current) && ReferenceEquals(current, state) && current.RefillSequence == sequence;
        CBaseCSGrenade? Carried() => pawn.WeaponServices?.MyWeapons.Select(h => h.Value)
            .FirstOrDefault(w => w is { IsValid: true, DesignerName: "weapon_decoy" })?.As<CBaseCSGrenade>();
        // grenade_thrown occurs inside native weapon code. Wait until it has spent
        // ammo, then feed native Redraw instead of trusting an empty inventory slot.
        Server.NextFrame(() =>
        {
            if (!Valid()) return;
            if (Carried() is { } grenade) RefillAmmo(pawn, grenade);
        });
        Server.RunOnTick(Server.TickCount + Math.Max(48, (int)Math.Ceiling(Config.RefillDelay / Server.TickInterval)), () =>
        {
            if (!Valid()) return;
            var grenade = Carried();
            if (grenade != null && (Ammo(pawn, grenade) <= 0 ||
                (grenade.EntityHandle.Raw == state.SpentWeapon && !grenade.PinPulled && grenade.ThrowTime <= Server.CurrentTime)))
            {
                // Deliver a fresh native carrier after the release animation. Merely
                // keeping the spent weapon in MyWeapons can leave empty viewmodel hands.
                var ammoIndex = grenade.VData?.PrimaryAmmoType;
                player.RemoveWeapons(); _refillReplacements++;
                if (ammoIndex is { } index && pawn.WeaponServices is { } oldServices && index < oldServices.Ammo.Length) oldServices.Ammo[index] = 0;
                state.RefillAt = Server.CurrentTime + 1;
                Server.NextFrame(() =>
                {
                    if (!Valid()) return;
                    state.RefillAt = Server.CurrentTime;
                    state.RefillPending = false;
                    Equip(player, false);
                });
                return;
            }
            state.RefillPending = false;
            Equip(player, false);
            if (Carried() is { } supplied && pawn.WeaponServices is { } services && services.ActiveWeapon.Value is not { IsValid: true })
            {
                services.ActiveWeapon.Raw = supplied.EntityHandle.Raw;
                NativeAPI.SchemaNetworkStateChanged(services.__m_pChainEntity.Handle,
                    (uint)Schema.GetSchemaOffset("CPlayer_WeaponServices", "m_hActiveWeapon"), uint.MaxValue, uint.MaxValue);
            }
        });
    }

    private void Tick()
    {
        if (!_ready || _unloaded) return;
        var now = Server.CurrentTime;
        TickImpactEffects();
        RestoreProbeFreezes(false);
        if (now >= _nextHousekeeping)
        {
            _nextHousekeeping = now + 0.1;
            DisableObjectives();
            foreach (var p in Players()) Equip(p, false);
            foreach (var key in _weaponModels.Where(p => !p.Value.Weapon.IsValid).Select(p => p.Key).ToArray()) _weaponModels.Remove(key);
        }
        foreach (var p in Players())
        {
            if (!p.PawnIsAlive || p.PlayerPawn.Value is not { IsValid: true, AbsOrigin: not null } pawn || !_players.TryGetValue(p.Slot, out var state) || state.Pawn != pawn.EntityHandle.Raw) continue;
            var active = pawn.WeaponServices?.ActiveWeapon.Value;
            if (Config.HeldSnowball && active is { IsValid: true, DesignerName: "weapon_decoy" }) ApplySnowballModel(active);
            UpdateHandAttachment(p, pawn, state, active);
        }
        TickBalls();
        if (_live && _rules is { WarmupPeriod: false, FreezePeriod: false, RoundWinStatus: 0 } && now >= _deadline)
        {
            _live = false;
            _rules.TerminateRound(3, RoundEndReason.RoundDraw);
        }
    }

    private void ResolveOwner(NativeSnowball ball)
    {
        if (ball.Owner != null || !ball.Entity.IsValid) return;
        var raw = ball.Entity.Thrower.Raw;
        ball.Owner = Players().FirstOrDefault(p => p.PlayerPawn.Raw == raw);
        if (ball.Owner != null) { ball.Pawn = raw; ball.Team = ball.Owner.TeamNum; }
    }

    private void InitializeProjectile(NativeSnowball ball)
    {
        if (!ball.Entity.IsValid || ball.Consumed || ball.Initialized) return;
        ResolveOwner(ball);
        if (!_resourcesRegistered || ball.Owner == null || _balls.Count > Config.MaximumProjectiles || (!_live && _rules?.WarmupPeriod != true)) { Retire(ball); return; }
        var grenade = ball.Entity;
        grenade.SetModel(SnowModel);
        grenade.AcceptInput("SetScale", value: (Config.Radius / 7.585433f).ToString(CultureInfo.InvariantCulture));
        grenade.DmgRadius = 0;
        // Preserve a non-zero native damage seed so contact still enters TakeDamage.
        // Only direct contact is allowed below; detonation damage is always blocked.
        grenade.Damage = 1;
        grenade.BounceSound = ""; grenade.ExplosionSound = "";
        ball.Initialized = true;
        try { PostponeDecoyThink(grenade); }
        catch (Exception ex) { Logger.LogError(ex, "Could not suppress native decoy callbacks; removing projectile."); Retire(ball); }
    }

    private static void PostponeDecoyThink(CDecoyProjectile grenade)
    {
        grenade.DetonateTime = Server.CurrentTime + 3600;
        grenade.ExpireTime = Server.CurrentTime + 3600;
        grenade.ShotsRemaining = 0;
        grenade.DecoyShotTick = Server.TickCount + 1024;
        grenade.NextThinkTick = Server.TickCount + 16;
        // CS2 also schedules native grenade callbacks in named contexts. Schema
        // supplies the inline stride; the CSS vector indexer only handles CHandle.
        var vector = grenade.ThinkFunctions;
        if (vector.Count is < 0 or > 32) throw new InvalidOperationException("Unexpected grenade think context count.");
        if (vector.Count == 0) return;
        var stride = Schema.GetClassSize("thinkfunc_t");
        if (stride is < 12 or > 256) throw new InvalidOperationException("Unexpected grenade think context size.");
        var data = NativeAPI.GetNetworkVectorElementAt(vector.Handle, 0);
        if (data == nint.Zero) return;
        for (var i = 0; i < vector.Count; i++)
        {
            var think = new thinkfunc_t(data + i * stride);
            if (think.NextThinkTick >= 0) think.NextThinkTick = Server.TickCount + 16;
        }
    }

    private void TickBalls()
    {
        foreach (var ball in _balls.Values.ToArray())
        {
            if (ball.Consumed) continue;
            if (!ball.Entity.IsValid || Server.CurrentTime >= ball.Expires) { Retire(ball); continue; }
            if (!ball.Initialized) { InitializeProjectile(ball); if (!ball.Initialized || ball.Consumed) continue; }
            if (ball.Owner is not { IsValid: true } owner || owner.PlayerPawn.Raw != ball.Pawn || owner.TeamNum != ball.Team)
            { Retire(ball); continue; }
            if (ball.Entity.Bounces > 0 || ball.Entity.TicksAtZeroVelocity > 1)
            { _walls++; PlaySnowballImpact(ball); Retire(ball); continue; }
            try { PostponeDecoyThink(ball.Entity); }
            catch (Exception ex) { Logger.LogError(ex, "Could not suppress native decoy callbacks; removing projectile."); Retire(ball); }
        }
    }

    private HookResult BeforeDamage(CCSPlayerPawn victim, CTakeDamageInfo info)
    {
        if (!_ready) return HookResult.Continue;
        if (info.Inflictor.Value is { IsValid: true, DesignerName: "decoy_projectile" } inflictor)
        {
            if (!_balls.TryGetValue(inflictor.EntityHandle.Raw, out var ball) || ball.Consumed)
            { info.Damage = 0; return HookResult.Handled; }
            ResolveOwner(ball);
            var target = Players().FirstOrDefault(p => p.PlayerPawn.Raw == victim.EntityHandle.Raw);
            // Cosmetic contact is separate from damage eligibility: teammates
            // still break a snowball, while expiry/detonation never make a puff.
            if (ball.Owner is { IsValid: true } owner && owner.PlayerPawn.Raw == ball.Pawn && owner.TeamNum == ball.Team &&
                target is { PawnIsAlive: true } && !ball.Entity.DamageDetonating &&
                (info.BitsDamageType & DamageTypes_t.DMG_BLAST) == 0)
                PlaySnowballImpact(ball, playerContact: ball.Entity.Bounces == 0);
            Retire(ball); // Removal is deferred; native TakeDamage still owns this entity.
            if (ball.Owner is not { IsValid: true } || ball.Owner.PlayerPawn.Raw != ball.Pawn || ball.Owner.TeamNum != ball.Team || target is not { PawnIsAlive: true } ||
                ball.Entity.Bounces > 0 ||
                ball.Entity.DamageDetonating || (info.BitsDamageType & DamageTypes_t.DMG_BLAST) != 0 ||
                !Ballistics.CanDamage(ball.Team, target.TeamNum, Config.FriendlyFire) || victim.EntityHandle.Raw == ball.Pawn)
            {
                if (target != null && target.TeamNum == ball.Team) _friendlyBlocks++;
                info.Damage = 0; return HookResult.Handled;
            }
            info.Damage = Config.Damage;
            info.DamageFlags |= TakeDamageFlags_t.DFLAG_IGNORE_ARMOR | TakeDamageFlags_t.DFLAG_SUPPRESS_DAMAGE_MODIFICATION;
            info.ShouldBleed = false;
            ball.VictimSlot = target.Slot; ball.HealthBefore = victim.Health;
            _hits++; _lastHit = $"attacker={ball.Owner.Slot} victim={target.Slot} pending={Config.Damage}";
            if (!ball.Owner.IsBot) ball.Owner.PrintToCenter($"Snowball hit! {Config.Damage} damage");
            return HookResult.Continue;
        }
        // No weapons other than native snowballs can damage players.
        if (info.Attacker.Value is { IsValid: true, DesignerName: "player" }) { info.Damage = 0; return HookResult.Handled; }
        return HookResult.Continue;
    }

    private static void Remove(CEntityInstance? entity) { if (entity is { IsValid: true }) entity.Remove(); }
    private void Retire(NativeSnowball ball, bool immediate = false)
    {
        if (ball.Consumed && !immediate) return;
        ball.Consumed = true;
        var raw = ball.Raw;
        var epoch = _epoch;
        void Finish()
        {
            if (epoch != _epoch) return;
            Remove(ball.Entity);
            if (_balls.TryGetValue(raw, out var current) && ReferenceEquals(current, ball)) _balls.Remove(raw);
        }
        if (immediate) Finish(); else Server.NextFrame(Finish);
    }
    private void ClearBalls(bool immediate = false) { foreach (var ball in _balls.Values.ToArray()) Retire(ball, immediate); }
    private void ClearHeld() { foreach (var state in _players.Values) Remove(state.Held); }
    private void ApplySnowballModel(CBasePlayerWeapon weapon)
    {
        var node = weapon.CBodyComponent?.SceneNode;
        var model = node?.GetSkeletonInstance().ModelState;
        _weaponModels.TryAdd(weapon.EntityHandle.Raw, (weapon, model?.ModelName ?? "", node?.Scale ?? 1, weapon.RenderMode, model?.MeshGroupMask));
        if (model?.ModelName != Config.HeldModel)
        {
            weapon.SetModel(Config.HeldModel);
            model = weapon.CBodyComponent?.SceneNode?.GetSkeletonInstance().ModelState;
            NotifyWeaponMesh(weapon);
        }
        if (weapon.RenderMode != RenderMode_t.kRenderNormal) { weapon.RenderMode = RenderMode_t.kRenderNormal; Utilities.SetStateChanged(weapon, "CBaseModelEntity", "m_nRenderMode"); }
        var scale = Config.HeldModelScale;
        if (node != null && Math.Abs(node.Scale - scale) > .0001f)
        {
            weapon.AcceptInput("SetScale", value: scale.ToString(CultureInfo.InvariantCulture));
            node.Scale = scale; node.AbsScale = scale; NotifyWeaponMesh(weapon);
        }
        if (model is { MeshGroupMask: 0 }) { model.MeshGroupMask = ulong.MaxValue; NotifyWeaponMesh(weapon); }
    }
    private static void NotifyWeaponMesh(CBasePlayerWeapon weapon)
    {
        NativeAPI.SchemaSetStateChanged(weapon.Handle, (uint)Schema.GetSchemaOffset("CBaseEntity", "m_CBodyComponent"), uint.MaxValue, uint.MaxValue);
        weapon.LastNetworkChange = Server.CurrentTime; weapon.IsSteadyState.Clear();
    }
    private void RestoreWeapons()
    {
        foreach (var saved in _weaponModels.Values)
        {
            if (!saved.Weapon.IsValid) continue;
            if (!string.IsNullOrEmpty(saved.Model)) saved.Weapon.SetModel(saved.Model);
            if (saved.Weapon.CBodyComponent?.SceneNode is { } node) { node.Scale = saved.Scale; node.AbsScale = saved.Scale; }
            saved.Weapon.RenderMode = saved.Mode;
            Utilities.SetStateChanged(saved.Weapon, "CBaseModelEntity", "m_nRenderMode");
            if (saved.Mesh is { } mask && saved.Weapon.CBodyComponent?.SceneNode?.GetSkeletonInstance().ModelState is { } model)
            { model.MeshGroupMask = mask; NotifyWeaponMesh(saved.Weapon); }
        }
        _weaponModels.Clear();
    }
    private void Forget(int slot)
    {
        if (_players.Remove(slot, out var state)) Remove(state.Held);
        foreach (var ball in _balls.Values.Where(b => b.Owner is not { IsValid: true } || b.Owner.Slot == slot).ToArray()) Retire(ball);
    }
    private void Reset(bool removeEntities)
    {
        _epoch++; _ready = false; _live = false;
        ClearImpactEffects(removeEntities);
        if (removeEntities) { ClearBalls(true); ClearHeld(); RestoreWeapons(); RestoreProbeFreezes(true); foreach (var visual in _diagnosticVisuals) Remove(visual); }
        _probeFreezes.Clear();
        _diagnosticVisuals.Clear();
        _weaponModels.Clear();
        _balls.Clear(); _players.Clear(); _nextHousekeeping = 0;
    }
    private string Status() => $"Snowball {ModuleVersion}: map={Server.MapName}; ready={_ready}; resources={_resourcesRegistered}; live={_live}; round={_round}; projectiles={_balls.Count}; throws={_throws}; hits={_hits}; walls={_walls}; friendlyBlocks={_friendlyBlocks}; damage={Config.Damage}; refillRequests={_refillRequests}; ammoRefills={_ammoRefills}; replacements={_refillReplacements}; effects=[{ImpactDiagnostics}]; sounds=[{SoundDiagnostics}]; lastHit=[{_lastHit}]; lastDeath=[{_lastDeath}]; selfTest=[{_lastSelfTest}]";
    private static bool Admin(CCSPlayerController? player, CommandInfo command)
    {
        if (player == null || AdminManager.PlayerHasPermissions(player, "@css/root")) return true;
        command.ReplyToCommand("Snowball diagnostics require @css/root or the server console."); return false;
    }
    private void SelfTest(CCSPlayerController? player, CommandInfo command)
    {
        if (!Admin(player, command)) return;
        Config.Validate();
        command.ReplyToCommand(Status());
        foreach (var current in Players())
        {
            var currentPawn = current.PlayerPawn.Value;
            var inventory = string.Join(",", currentPawn?.WeaponServices?.MyWeapons.Select(h => h.Value).Where(w => w is { IsValid: true }).Select(w => w!.DesignerName) ?? []);
            var activeName = currentPawn?.WeaponServices?.ActiveWeapon.Value is { IsValid: true } active ? active.DesignerName : "none";
            var activeWeapon = currentPawn?.WeaponServices?.ActiveWeapon.Value;
            var grenade = activeWeapon is { IsValid: true, DesignerName: "weapon_decoy" } ? activeWeapon.As<CBaseCSGrenade>() : null;
            var modelNameNow = activeWeapon?.CBodyComponent?.SceneNode?.GetSkeletonInstance().ModelState.ModelName ?? "none";
            command.ReplyToCommand($"PLAYER slot={current.Slot} userId={current.UserId} team={current.TeamNum} hp={currentPawn?.Health ?? 0} alive={current.PawnIsAlive} bot={current.IsBot} active={activeName} inventory=[{inventory}] model={modelNameNow} scale={activeWeapon?.CBodyComponent?.SceneNode?.Scale:F4} ammo={(grenade != null && currentPawn != null ? Ammo(currentPawn, grenade) : -1)} held={grenade?.IsHeldByPlayer} redraw={grenade?.Redraw} throwTime={grenade?.ThrowTime:F3} hand=[{(_players.TryGetValue(current.Slot, out var handState) ? handState.HandStatus : "none")}]");
        }
        if (!_ready || !_resourcesRegistered) { command.ReplyToCommand("FAIL: load/reload the current map with Snowball enabled first."); return; }
        var p = Players().FirstOrDefault(p => p.PawnIsAlive && p.PlayerPawn.Value?.AbsOrigin != null);
        if (p?.PlayerPawn.Value is not { } pawn) { command.ReplyToCommand("READY: resources/game rules configured. Add a bot for model and trace checks."); return; }
        var at = Eye(pawn);
        var visual = CreateVisual(at); var modelValid = visual.IsValid;
        _diagnosticVisuals.Add(visual);
        var modelName = visual.CBodyComponent?.SceneNode?.GetSkeletonInstance().ModelState.ModelName;
        var scale = visual.CBodyComponent?.SceneNode?.Scale;
        var grenadeMesh = pawn.WeaponServices?.ActiveWeapon.Value?.CBodyComponent?.SceneNode?.GetSkeletonInstance().ModelState.MeshGroupMask;
        var inventories = string.Join(";", Players().Where(p => p.PawnIsAlive).Select(p => $"slot{p.Slot}=" + string.Join(",", p.PlayerPawn.Value?.WeaponServices?.MyWeapons.Select(h => h.Value).Where(w => w is { IsValid: true }).Select(w => w!.DesignerName) ?? [])));
        var trace = Trace.TraceHullShape(Native(at), Native(at - new Vec3(0, 0, 256)), new(-3, -3, -3), new(3, 3, 3), pawn, _trace);
        command.ReplyToCommand($"SELFTEST entity={modelValid}; model={modelName}; scale={scale:F4}/{Config.Radius / 7.585433f:F4}; grenadeMesh={grenadeMesh}; inventory=[{inventories}]; traceFraction={trace.Fraction:F3}; hit={trace.DidHit()}; objectives={!_rules!.MapHasBombTarget && !_rules.MapHasBombZone && !_rules.MapHasRescueZone && !_rules.BombPlanted}; bombTargetsDisabled={_bombTargets.Values.All(t => !t.Target.IsValid || t.Target.Disabled)}; use css_snowball_probe for native damage/kill tests.");
        _lastSelfTest = "waiting for prop survival check";
        var epoch = _epoch;
        Server.RunOnTick(Server.TickCount + 2, () =>
        {
            if (_unloaded || epoch != _epoch) return;
            var survives = visual.IsValid;
            var actualModel = survives ? visual.CBodyComponent?.SceneNode?.GetSkeletonInstance().ModelState.ModelName : "deleted";
            var actualScale = survives ? visual.CBodyComponent?.SceneNode?.Scale : null;
            _lastSelfTest = $"survivedTwoTicks={survives}; model={actualModel}; scale={actualScale:F4}/{Config.Radius / 7.585433f:F4}; grenadeMesh={grenadeMesh}";
            Logger.LogInformation("Snowball SELFTEST {Result}", _lastSelfTest);
            _diagnosticVisuals.Remove(visual); Remove(visual);
        });
    }
    private void Probe(CCSPlayerController? player, CommandInfo command)
    {
        if (!Admin(player, command)) return;
        if (!_ready || !_resourcesRegistered || command.ArgCount < 3 || !int.TryParse(command.GetArg(1), out var source) || !int.TryParse(command.GetArg(2), out var target))
        { command.ReplyToCommand("Usage: css_snowball_probe <attacker bot slot> <target bot slot> [1..2]; current map must be precached and round live/warmup."); return; }
        var attacker = Utilities.GetPlayerFromSlot(source); var victim = Utilities.GetPlayerFromSlot(target);
        var count = command.ArgCount > 3 && int.TryParse(command.GetArg(3), out var n) ? Math.Clamp(n, 1, 2) : 1;
        if (source == target || attacker is not { IsValid: true, IsBot: true, PawnIsAlive: true } || victim is not { IsValid: true, IsBot: true, PawnIsAlive: true })
        { command.ReplyToCommand("Both slots must be different living bots; humans are never probe targets."); return; }
        var epoch = _epoch; var sourcePawn = attacker.PlayerPawn.Raw; var targetPawn = victim.PlayerPawn.Raw;
        for (var i = 0; i < count; i++)
        {
            var delayTicks = i * 96 + 1;
            Server.RunOnTick(Server.TickCount + delayTicks, () =>
            {
                if (_unloaded || epoch != _epoch || !attacker.IsValid || !victim.IsValid || !attacker.PawnIsAlive || !victim.PawnIsAlive || attacker.PlayerPawn.Raw != sourcePawn || victim.PlayerPawn.Raw != targetPawn) return;
                var a = Eye(attacker.PlayerPawn.Value!); var b = Copy(victim.PlayerPawn.Value!.AbsOrigin!) + new Vec3(0, 0, 38);
                var direction = Vec3.Normalize(b - a);
                SpawnProbeGrenade(attacker, a, direction * 750);
            });
        }
        command.ReplyToCommand($"PROBE queued {count} native decoy projectile(s), attacker={source} victim={target}; query css_snowball_status after impact.");
    }

    private void SpawnProbeGrenade(CCSPlayerController owner, Vec3 origin, Vec3 velocity)
    {
        if (owner.PlayerPawn.Value is not { IsValid: true } pawn) return;
        var grenade = Utilities.CreateEntityByName<CDecoyProjectile>("decoy_projectile") ?? throw new InvalidOperationException("Could not create native decoy projectile.");
        grenade.DispatchSpawn();
        grenade.ItemIndex = 47;
        grenade.Thrower.Raw = pawn.EntityHandle.Raw; grenade.OriginalThrower.Raw = pawn.EntityHandle.Raw;
        grenade.OwnerEntity.Raw = pawn.EntityHandle.Raw; grenade.TeamNum = owner.TeamNum;
        grenade.InitialPosition.X = origin.X; grenade.InitialPosition.Y = origin.Y; grenade.InitialPosition.Z = origin.Z;
        grenade.InitialVelocity.X = velocity.X; grenade.InitialVelocity.Y = velocity.Y; grenade.InitialVelocity.Z = velocity.Z;
        grenade.Teleport(Native(origin), new QAngle(), Native(velocity));
        if (_balls.TryGetValue(grenade.EntityHandle.Raw, out var ball)) InitializeProjectile(ball);
    }

    private void TestLane(CCSPlayerController? player, CommandInfo command)
    {
        if (!Admin(player, command)) return;
        if (!_ready || command.ArgCount < 3 || !int.TryParse(command.GetArg(1), out var source) || !int.TryParse(command.GetArg(2), out var target))
        { command.ReplyToCommand("Usage: css_snowball_testlane <attacker bot slot> <target bot slot>"); return; }
        var attacker = Utilities.GetPlayerFromSlot(source); var victim = Utilities.GetPlayerFromSlot(target);
        if (source == target || attacker is not { IsValid: true, IsBot: true, PawnIsAlive: true } || victim is not { IsValid: true, IsBot: true, PawnIsAlive: true })
        { command.ReplyToCommand("Both slots must be different living bots. Stop bot movement for repeatable diagnostics."); return; }
        var a = attacker.PlayerPawn.Value!; var v = victim.PlayerPawn.Value!;
        var world = new TraceOptions { InteractsWith = Contents.Solid | Contents.Window | Contents.PhysicsProp | Contents.WorldGeometry | Contents.StaticLevel | Contents.PlayerClip, InteractsExclude = Contents.Player | Contents.Npc | Contents.Hitbox | Contents.Trigger };
        var origin = Copy(a.AbsOrigin!);
        foreach (var distance in new[] { 96f, 128f, 64f })
        for (var angle = 0; angle < 360; angle += 45)
        {
            var candidate = origin + Ballistics.Forward(0, angle) * distance;
            var path = Trace.TraceHullShape(Native(origin + new Vec3(0, 0, 2)), Native(candidate + new Vec3(0, 0, 2)), new(-17, -17, 0), new(17, 17, 70), a, world);
            if (path.DidHit()) continue;
            var floor = Trace.TraceHullShape(Native(candidate + new Vec3(0, 0, 16)), Native(candidate - new Vec3(0, 0, 64)), new(-16, -16, 0), new(16, 16, 70), a, world);
            if (!floor.DidHit() || floor.IsAllSolid || floor.Normal.Z < 0.7f) continue;
            var destination = Copy(floor.EndPos) + new Vec3(0, 0, 1);
            var occupied = Players().Any(p => p.EntityHandle.Raw != victim.EntityHandle.Raw && p.EntityHandle.Raw != attacker.EntityHandle.Raw && p.PawnIsAlive && p.PlayerPawn.Value?.AbsOrigin is { } at && Vec3.Distance(Copy(at), destination) < 40);
            if (occupied) continue;
            v.Teleport(Native(destination), new QAngle(0, angle + 180, 0), new Vector());
            a.Teleport(angles: new QAngle(0, angle, 0), velocity: new Vector());
            FreezeProbeBot(a); FreezeProbeBot(v);
            command.ReplyToCommand($"TESTLANE attacker={source} team={attacker.TeamNum} hp={a.Health} origin={origin}; victim={target} team={victim.TeamNum} hp={v.Health} origin={destination}; distance={distance}; these two bots frozen for 10 seconds. Use css_snowball_probe {source} {target} 2.");
            return;
        }
        command.ReplyToCommand("TESTLANE: no clear, supported local lane found; no bot was moved.");
    }

    private void FreezeProbeBot(CCSPlayerPawn pawn)
    {
        var raw = pawn.EntityHandle.Raw;
        if (_probeFreezes.TryGetValue(raw, out var saved)) _probeFreezes[raw] = saved with { Until = Server.CurrentTime + 10 };
        else _probeFreezes[raw] = new(pawn, pawn.MoveType, pawn.ActualMoveType, Server.CurrentTime + 10);
        pawn.MoveType = pawn.ActualMoveType = MoveType_t.MOVETYPE_NONE;
        pawn.Teleport(velocity: new Vector());
        Utilities.SetStateChanged(pawn, "CBaseEntity", "m_MoveType");
    }
    private void RestoreProbeFreezes(bool all)
    {
        foreach (var (raw, saved) in _probeFreezes.ToArray())
        {
            var pawn = saved.Pawn;
            if (!all && pawn.IsValid && pawn.Health > 0 && Server.CurrentTime < saved.Until) continue;
            _probeFreezes.Remove(raw);
            if (!pawn.IsValid || pawn.EntityHandle.Raw != raw || pawn.Health <= 0) continue;
            if (pawn.MoveType == MoveType_t.MOVETYPE_NONE) pawn.MoveType = saved.Move;
            if (pawn.ActualMoveType == MoveType_t.MOVETYPE_NONE) pawn.ActualMoveType = saved.Actual;
            Utilities.SetStateChanged(pawn, "CBaseEntity", "m_MoveType");
        }
    }

    public override void Unload(bool hotReload)
    {
        _unloaded = true;
        Reset(true);
        if (_rules != null && _originalObjectives is { } objectives)
        { _rules.MapHasBombTarget = objectives.BombTarget; _rules.MapHasBombZone = objectives.BombZone; _rules.MapHasRescueZone = objectives.Rescue; }
        foreach (var (raw, saved) in _bombTargets)
            if (saved.Target.IsValid && saved.Target.EntityHandle.Raw == raw && saved.Target.Disabled) saved.Target.Disabled = saved.Disabled;
        _bombTargets.Clear();
#pragma warning disable CS0618
        foreach (var (name, snapshot) in _cvars)
            if (ConVar.Find(name) is { } cvar && cvar.StringValue == snapshot.Applied) cvar.StringValue = snapshot.Old;
#pragma warning restore CS0618
        Logger.LogInformation("Snowball unloaded. Reload the current map to restore removed map weapons/objectives.");
    }
}
