using System.Text;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.UserMessages;

namespace Snowball;

public sealed partial class SnowballPlugin
{
    // Source 2 sound-event IDs use lowercase MurmurHash2 with the SRC2 seed.
    // The stock game_sounds_weapons resource supplies these event names.
    private static readonly HashSet<string> HESoundNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "HEGrenade.PullPin_Grenade", "HEGrenade.PullPin_Grenade_Start", "HEGrenade.Draw",
        "HEGrenade.PullPin",
        "HEGrenade.Draw.Ring", "HEGrenade.Inspect01.Handles", "HEGrenade.Inspect02.Catch",
        "HEGrenade.Inspect02.Toss1", "HEGrenade.Inspect02.Toss2",
        "Radio.FireInTheHole"
    };
    private static readonly HashSet<uint> HESoundHashes = HESoundNames.Select(SoundEventHash).ToHashSet();
    private static readonly HashSet<string> GrenadeGearNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Grenade.Throw.Gear", "Grenade.ThrowUnder.Gear", "Grenade.PullPin.Gear",
        "Grenade.PreThrow.Gear", "Draw.Gear", "BaseGrenade.JumpThrow"
    };
    private static readonly HashSet<uint> GrenadeGearHashes = GrenadeGearNames.Select(SoundEventHash).ToHashSet();
    private static readonly uint HEThrowHash = SoundEventHash("HEGrenade.Throw");
    private static readonly uint SnowballThrowHash = SoundEventHash("Snowball.Throw");
    private static readonly uint SnowballImpactHash = SoundEventHash("Snowball.Impact");
    private static readonly HashSet<uint> SnowballSoundHashes = new()
    {
        SnowballThrowHash, SnowballImpactHash, SoundEventHash("Snowball.HitPlayerFace")
    };
    private int _soundsSuppressed;
    private int _impactSoundMessages;
    private string SoundDiagnostics => $"soundsSuppressed={_soundsSuppressed}; impactSoundMessages={_impactSoundMessages}";

    private void InstallSnowballSounds()
    {
        // These hooks cover networked sound messages. Stock localplayeronly
        // animation audio can be predicted entirely by the client and never
        // reaches either hook; replacing the actual weapon model is separate.
        HookUserMessage((int)EBaseGameEvents.GE_SosStartSoundEvent, message =>
        {
            if (!_ready || _unloaded || !message.HasField("soundevent_hash")) return HookResult.Continue;
            var hash = message.ReadUInt("soundevent_hash");
            if (hash == SnowballImpactHash) _impactSoundMessages++;
            if (SnowballSoundHashes.Contains(hash)) return HookResult.Continue;
            var index = message.HasField("source_entity_index") ? message.ReadInt("source_entity_index") : -1;
            var (controlled, projectile) = SnowballSoundSource(index);
            if (hash == HEThrowHash && controlled)
            {
                _soundsSuppressed++;
                return HookResult.Handled;
            }
            if (projectile || (controlled && (HESoundHashes.Contains(hash) || GrenadeGearHashes.Contains(hash))))
            {
                _soundsSuppressed++;
                return HookResult.Handled;
            }
            return HookResult.Continue;
        });
        HookUserMessage((int)ECstrike15UserMessages.CS_UM_WeaponSound, message =>
        {
            if (!_ready || _unloaded || !message.HasField("sound")) return HookResult.Continue;
            var sound = message.ReadString("sound");
            if (sound.StartsWith("Snowball.", StringComparison.OrdinalIgnoreCase)) return HookResult.Continue;
            var index = message.HasField("entidx") ? message.ReadInt("entidx") : -1;
            var (controlled, projectile) = SnowballSoundSource(index);
            if (controlled && sound.Equals("HEGrenade.Throw", StringComparison.OrdinalIgnoreCase))
            {
                _soundsSuppressed++;
                return HookResult.Handled;
            }
            if (projectile || (controlled && (HESoundNames.Contains(sound) || GrenadeGearNames.Contains(sound))))
            {
                _soundsSuppressed++;
                return HookResult.Handled;
            }
            return HookResult.Continue;
        });
    }

    private (bool Controlled, bool Projectile) SnowballSoundSource(int index)
    {
        if (index < 0 || index >= 32768) return (false, false);
        var source = Utilities.GetEntityFromIndex<CBaseEntity>(index);
        if (source is not { IsValid: true }) return (false, false);
        if (source.DesignerName == ProjectileName) return (true, true);
        if (source.DesignerName == WeaponName) return (true, false);
        if (source.DesignerName != "player") return (false, false);
        return (_players.Values.Any(state => state.Pawn == source.EntityHandle.Raw), false);
    }

    internal static uint SoundEventHash(string name)
    {
        var bytes = Encoding.UTF8.GetBytes(name.ToLowerInvariant());
        unchecked
        {
            const uint multiplier = 0x5bd1e995;
            uint hash = 0x53524332 ^ (uint)bytes.Length;
            var offset = 0;
            while (offset + 4 <= bytes.Length)
            {
                uint value = (uint)(bytes[offset] | bytes[offset + 1] << 8 | bytes[offset + 2] << 16 | bytes[offset + 3] << 24);
                value *= multiplier;
                value ^= value >> 24;
                value *= multiplier;
                hash = hash * multiplier ^ value;
                offset += 4;
            }
            var remaining = bytes.Length - offset;
            if (remaining == 3) hash ^= (uint)bytes[offset + 2] << 16;
            if (remaining >= 2) hash ^= (uint)bytes[offset + 1] << 8;
            if (remaining >= 1) { hash ^= bytes[offset]; hash *= multiplier; }
            hash ^= hash >> 13;
            hash *= multiplier;
            hash ^= hash >> 15;
            return hash;
        }
    }
}
