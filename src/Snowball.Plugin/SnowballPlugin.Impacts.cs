using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Memory;
using CounterStrikeSharp.API.Modules.Utils;
using Microsoft.Extensions.Logging;
using Vec3 = System.Numerics.Vector3;

namespace Snowball;

public sealed partial class SnowballPlugin
{
    // Stock snow flecks with short puff/splash children, all using CP0.
    // This world-space effect has no snowball screen overlay or distance CP dependency.
    private const string ImpactParticle = "particles/impact_fx/impact_snow_cheap2.vpcf";
    private const double ImpactLifetime = 1.6; // Longest stock impact sample is 1.281 seconds.
    private const int MaximumImpactEffects = 128;
    private sealed record ImpactEffect(CParticleSystem Entity, double Expires);
    private readonly Dictionary<uint, ImpactEffect> _impactEffects = [];
    private int _impactPuffs, _impactSoundRequests, _impactFailures;
    private string _lastImpactEffect = "none";
    private string ImpactDiagnostics => $"active={_impactEffects.Count}; puffs={_impactPuffs}; soundRequests={_impactSoundRequests}; failures={_impactFailures}; volume={Config.ImpactVolume:F2}; last={_lastImpactEffect}";

    private void PlaySnowballImpact(NativeSnowball ball, bool playerContact = false)
    {
        if (ball.ImpactPlayed || !_ready || !_resourcesRegistered) return;
        ball.ImpactPlayed = true; // Native damage and the bounce tick can observe the same contact.
        try
        {
            if (!ball.Entity.IsValid || ball.Entity.AbsOrigin is not { } origin) return;
            var position = Copy(origin); // Snapshot before the native projectile is retired.
            if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z)) return;
            // Aim the stock burst's +Z spray axis out of the contact:
            // reflected velocity for walls, back toward the thrower for players.
            var outward = Copy(ball.Entity.AbsVelocity) * (playerContact ? -1 : 1);
            if (!float.IsFinite(outward.X) || !float.IsFinite(outward.Y) || !float.IsFinite(outward.Z) || outward.LengthSquared() < 1)
                outward = Vec3.UnitZ;
            outward = Vec3.Normalize(outward);
            SpawnImpactEffect(position + outward, outward);
        }
        catch (Exception ex) { ImpactFailure(ex); }
    }

    private void ImpactTest(CCSPlayerController? player, CommandInfo command)
    {
        if (!Admin(player, command)) return;
        if (!_ready || !_resourcesRegistered || command.ArgCount != 2 || !int.TryParse(command.GetArg(1), out var slot))
        { command.ReplyToCommand("Usage: css_snowball_impacttest <alive slot>; current map must be precached."); return; }
        var target = Utilities.GetPlayers().FirstOrDefault(candidate => candidate.Slot == slot);
        if (target is not { IsValid: true, PawnIsAlive: true } || target.PlayerPawn.Value is not { IsValid: true } pawn)
        { command.ReplyToCommand("The selected slot must have a living pawn."); return; }
        var epoch = _epoch;
        var round = _round;
        var pawnRaw = pawn.EntityHandle.Raw;
        Server.RunOnTick(Server.TickCount + (int)Math.Ceiling(2 / Server.TickInterval), () =>
        {
            if (_unloaded || !_ready || !_resourcesRegistered || epoch != _epoch || round != _round ||
                !target.IsValid || !target.PawnIsAlive || target.PlayerPawn.Raw != pawnRaw || !pawn.IsValid) return;
            var angles = pawn.EyeAngles;
            var position = Eye(pawn) + Ballistics.Forward(angles.X, angles.Y) * 96;
            SpawnImpactEffect(position, Vec3.UnitZ);
        });
        command.ReplyToCommand($"IMPACTTEST queued one production puff for slot={slot} in two seconds, 96 units in front of its eye; query css_snowball_status afterward.");
    }

    private void SpawnImpactEffect(Vec3 position, Vec3 outward)
    {
        if (!_ready || !_resourcesRegistered || !float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z)) return;
        CParticleSystem? puff = null;
        try
        {
            var degrees = 180f / MathF.PI;
            // With zero roll, positive pitch rotates local +Z toward the yaw direction.
            // UnitZ therefore uses the stock upright orientation (pitch/yaw zero).
            var angles = new QAngle(MathF.Atan2(MathF.Sqrt(outward.X * outward.X + outward.Y * outward.Y), outward.Z) * degrees,
                MathF.Atan2(outward.Y, outward.X) * degrees, 0);
            TickImpactEffects();
            if (_impactEffects.Count >= MaximumImpactEffects)
                RemoveImpactEffect(_impactEffects.MinBy(pair => pair.Value.Expires).Key);

            puff = Utilities.CreateEntityByName<CParticleSystem>("info_particle_system")
                ?? throw new InvalidOperationException("Could not create snow impact particle.");
            var defaultDataCP = puff.DataCP;
            var defaultTintCP = puff.TintCP;
            using var keys = new CEntityKeyValues();
            keys.SetString("effect_name", ImpactParticle);
            keys.SetBool("start_active", false);
            keys.SetInt("data_cp", -1);
            keys.SetInt("tint_cp", -1);
            // The stock burst and its children need only CP0 and supply their own snow tint.
            puff.Teleport(Native(position), angles, new Vector());
            puff.DispatchSpawn(keys);
            var effect = new ImpactEffect(puff, Server.CurrentTime + ImpactLifetime);
            var raw = puff.EntityHandle.Raw;
            _impactEffects.Add(raw, effect);
            var epoch = _epoch;
            var round = _round;
            Server.NextFrame(() =>
            {
                if (_unloaded || epoch != _epoch || round != _round ||
                    !_impactEffects.TryGetValue(raw, out var current) || !ReferenceEquals(current, effect) || !effect.Entity.IsValid) return;
                try
                {
                    effect.Entity.AcceptInput("Start");
                    _impactPuffs++;
                    _lastImpactEffect = $"active:{effect.Entity.Active},name:{effect.Entity.EffectName},position:{effect.Entity.AbsOrigin},effectIndex:{effect.Entity.EffectIndex.Value},startTime:{effect.Entity.StartTime:F3},currentTime:{Server.CurrentTime:F3},preSimTime:{effect.Entity.PreSimTime:F3},frozen:{effect.Entity.Frozen},dataCP:{effect.Entity.DataCP},tintCP:{effect.Entity.TintCP},constructorCP:{defaultDataCP}/{defaultTintCP},serverCPs:{ImpactControlPointDiagnostics(effect.Entity)}";
                    if (Config.ImpactVolume > 0)
                    {
                        // Keep this independent emitter alive after the grenade disappears,
                        // otherwise its attached sound can end before the sample finishes.
                        effect.Entity.EmitSound("Snowball.Impact", volume: Config.ImpactVolume);
                        _impactSoundRequests++;
                    }
                }
                catch (Exception ex) { ImpactFailure(ex); RemoveImpactEffect(raw); }
            });
        }
        catch (Exception ex)
        {
            ImpactFailure(ex);
            if (puff is { IsValid: true })
            {
                if (_impactEffects.ContainsKey(puff.EntityHandle.Raw)) RemoveImpactEffect(puff.EntityHandle.Raw);
                else { try { puff.Remove(); } catch (Exception cleanup) { ImpactFailure(cleanup); } }
            }
        }
    }

    private static string ImpactControlPointDiagnostics(CParticleSystem entity)
    {
        // Vector is a managed wrapper in CSS; read the native Vector[4] as twelve
        // floats instead of constructing the generated Span<Vector> over native memory.
        var points = Schema.GetFixedArray<float>(entity.Handle, "CParticleSystem", "m_vServerControlPoints", 12);
        var assignments = entity.ServerControlPointAssignments;
        var values = new string[4];
        for (var i = 0; i < values.Length; i++)
            values[i] = $"{assignments[i]}=({points[i * 3]:F1}/{points[i * 3 + 1]:F1}/{points[i * 3 + 2]:F1})";
        return string.Join("|", values);
    }

    private void TickImpactEffects()
    {
        foreach (var (raw, effect) in _impactEffects.ToArray())
            if (!effect.Entity.IsValid || Server.CurrentTime >= effect.Expires) RemoveImpactEffect(raw);
    }

    private void RemoveImpactEffect(uint raw)
    {
        if (!_impactEffects.Remove(raw, out var effect) || !effect.Entity.IsValid) return;
        try { effect.Entity.AcceptInput("DestroyImmediately"); }
        catch (Exception ex) { ImpactFailure(ex); }
        try { Remove(effect.Entity); }
        catch (Exception ex) { ImpactFailure(ex); }
    }

    private void ClearImpactEffects(bool removeEntities)
    {
        if (removeEntities)
            foreach (var raw in _impactEffects.Keys.ToArray()) RemoveImpactEffect(raw);
        _impactEffects.Clear();
    }

    private void ImpactFailure(Exception error)
    {
        _impactFailures++;
        if (_impactFailures <= 3) Logger.LogWarning(error, "Snowball impact effect failed; gameplay continues.");
    }
}
