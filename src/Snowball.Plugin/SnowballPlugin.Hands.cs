using System.Drawing;
using System.Globalization;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Memory;
using CounterStrikeSharp.API.Modules.Utils;
using Vec3 = System.Numerics.Vector3;

namespace Snowball;

public sealed partial class SnowballPlugin
{
    private int _handRevision;

    private void UpdateHandAttachment(CCSPlayerController player, CCSPlayerPawn pawn, PlayerState state, CBasePlayerWeapon? active)
    {
        if (!Config.HeldSnowball || Config.HeldAttachmentMode == 0 || active is not { IsValid: true, DesignerName: "weapon_decoy" })
        {
            Remove(state.Held); state.Held = null; state.HeldWeapon = 0; state.HandStatus = "disabled/no active snowball";
            return;
        }
        var raw = active.EntityHandle.Raw;
        if (state.HeldRevision != _handRevision || state.HeldWeapon != raw)
        {
            Remove(state.Held); state.Held = null;
            state.HeldRevision = _handRevision; state.HeldWeapon = raw;
            try
            {
                var parent = Config.HeldAttachmentMode == 1 ? (CBaseModelEntity)active : pawn;
                var attachment = Config.HeldAttachmentMode == 2 ? "weapon_hand_r" : Config.HeldAttachmentMode == 3 ? "weapon" : "root";
                var prop = CreateVisual(parent.AbsOrigin is { } at ? Copy(at) : Eye(pawn));
                state.Held = prop;
                prop.Teleport(parent.AbsOrigin, parent.AbsRotation, new Vector());
                prop.AcceptInput("SetParent", parent, parent, "!activator");
                if (attachment != "root") prop.AcceptInput("SetParentAttachment", parent, parent, attachment);
                var node = prop.CBodyComponent?.SceneNode ?? throw new InvalidOperationException("No hand scene node.");
                if (attachment != "root" && (node.ParentAttachmentOrBone < 0 || node.HierarchyAttachName.Value == 0))
                    throw new InvalidOperationException($"Parent does not expose {attachment}.");
                node.ForceParentToBeNetworked = true;
                var parentScale = parent.CBodyComponent?.SceneNode?.AbsScale ?? 1;
                prop.AcceptInput("SetScale", value: (Config.HeldAttachmentScale / Math.Max(.05f, parentScale)).ToString(CultureInfo.InvariantCulture));
                node.Scale = Config.HeldAttachmentScale / Math.Max(.05f, parentScale);
                node.AbsScale = Config.HeldAttachmentScale;
                var epoch = _epoch;
                var revision = _handRevision;
                Server.NextFrame(() =>
                {
                    if (_unloaded || epoch != _epoch || revision != _handRevision || !prop.IsValid || state.Held != prop) return;
                    if (prop.AbsOrigin is { } origin && prop.AbsRotation is { } angles)
                    {
                        var offset = LocalOffset(new(Config.HeldOffsetX, Config.HeldOffsetY, Config.HeldOffsetZ), angles);
                        prop.Teleport(Native(Copy(origin) + offset), angles, new Vector());
                    }
                    NativeAPI.SchemaSetStateChanged(prop.Handle, (uint)Schema.GetSchemaOffset("CBaseEntity", "m_CBodyComponent"), uint.MaxValue, uint.MaxValue);
                    prop.LastNetworkChange = Server.CurrentTime; prop.IsSteadyState.Clear();
                    state.HandStatus = $"mode={Config.HeldAttachmentMode} parent={parent.DesignerName} attachment={attachment} bone={node.ParentAttachmentOrBone} scale={node.Scale:F3}/{node.AbsScale:F3} offset={Config.HeldOffsetX},{Config.HeldOffsetY},{Config.HeldOffsetZ} position={prop.AbsOrigin}";
                });
            }
            catch (Exception ex)
            {
                Remove(state.Held); state.Held = null; state.HandStatus = "attachment failed: " + ex.Message;
            }
        }
        if (state.Held is not { IsValid: true } held) return;
        var grenade = active.As<CBaseCSGrenade>();
        var visible = grenade.IsHeldByPlayer && grenade.ThrowTime <= 0 && Ammo(pawn, grenade) > 0;
        var color = visible ? Color.White : Color.FromArgb(0, 255, 255, 255);
        if (held.Render.ToArgb() != color.ToArgb()) { held.Render = color; Utilities.SetStateChanged(held, "CBaseModelEntity", "m_clrRender"); }
    }

    private static Vec3 LocalOffset(Vec3 local, QAngle angles)
    {
        var pitch = angles.X * MathF.PI / 180; var yaw = angles.Y * MathF.PI / 180; var roll = angles.Z * MathF.PI / 180;
        var cp = MathF.Cos(pitch); var sp = MathF.Sin(pitch); var cy = MathF.Cos(yaw); var sy = MathF.Sin(yaw); var cr = MathF.Cos(roll); var sr = MathF.Sin(roll);
        var forward = new Vec3(cp * cy, cp * sy, -sp);
        var left = new Vec3(sr * sp * cy - cr * sy, sr * sp * sy + cr * cy, sr * cp);
        var up = new Vec3(cr * sp * cy + sr * sy, cr * sp * sy - sr * cy, cr * cp);
        return local.X * forward + local.Y * left + local.Z * up;
    }

    private void HandCommand(CCSPlayerController? player, CommandInfo command)
    {
        if (!Admin(player, command)) return;
        if (command.ArgCount < 2 || !int.TryParse(command.GetArg(1), out var mode) || mode is < 0 or > 3)
        { command.ReplyToCommand("Usage: css_snowball_hand <0 off | 1 weapon root | 2 pawn weapon_hand_r | 3 pawn weapon> [x y z [absolute scale]]; offsets -64..64, scale .05..2. Changes last until reload."); return; }
        var x = 0f; var y = 0f; var z = 0f; var scale = Config.HeldAttachmentScale;
        if (command.ArgCount is 3 or 4 || (command.ArgCount >= 5 && (!Float(command.GetArg(2), -64, 64, out x) || !Float(command.GetArg(3), -64, 64, out y) || !Float(command.GetArg(4), -64, 64, out z))) ||
            (command.ArgCount >= 6 && !Float(command.GetArg(5), .05f, 2, out scale)))
        { command.ReplyToCommand("Invalid hand offset/scale; settings unchanged."); return; }
        Config.HeldAttachmentMode = mode; Config.HeldOffsetX = x; Config.HeldOffsetY = y; Config.HeldOffsetZ = z; Config.HeldAttachmentScale = scale;
        _handRevision++;
        foreach (var p in Players())
            if (p.PawnIsAlive && p.PlayerPawn.Value is { IsValid: true } pawn && _players.TryGetValue(p.Slot, out var state))
                UpdateHandAttachment(p, pawn, state, pawn.WeaponServices?.ActiveWeapon.Value);
        command.ReplyToCommand($"HAND mode={mode}; offset={x},{y},{z}; absoluteScale={scale}; use css_snowball_selftest after one tick for resolved attachment.");
    }

    private static bool Float(string text, float min, float max, out float value) => float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value) && value >= min && value <= max;

    private void HandScaleCommand(CCSPlayerController? player, CommandInfo command)
    {
        if (!Admin(player, command)) return;
        if (command.ArgCount != 2 || !Float(command.GetArg(1), .05f, 2, out var scale))
        { command.ReplyToCommand("Usage: css_snowball_scale <0.05..2>; changes held weapon scale only, not projectile size/damage."); return; }
        Config.HeldModelScale = scale;
        _handRevision++;
        foreach (var p in Players())
            if (p.PlayerPawn.Value?.WeaponServices?.ActiveWeapon.Value is { IsValid: true, DesignerName: "weapon_decoy" } weapon) ApplySnowballModel(weapon);
        command.ReplyToCommand($"HELD MODEL scale={scale}; child scale={Config.HeldAttachmentScale}; projectile radius={Config.Radius}. Changes last until reload.");
    }
}
