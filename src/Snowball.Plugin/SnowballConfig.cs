using CounterStrikeSharp.API.Core;

namespace Snowball;

public sealed class SnowballConfig : BasePluginConfig
{
    public int Damage { get; set; } = 50;
    public int Health { get; set; } = 100;
    public float RefillDelay { get; set; } = 0.35f;
    public float Radius { get; set; } = 3;
    public float Lifetime { get; set; } = 5;
    public int RoundSeconds { get; set; } = 120;
    public bool FriendlyFire { get; set; }
    public bool HeldSnowball { get; set; } = true;
    public string HeldModel { get; set; } = SnowballPlugin.SnowModel;
    public float HeldModelScale { get; set; } = 0.22f;
    public int HeldAttachmentMode { get; set; } = 1;
    public float HeldOffsetX { get; set; }
    public float HeldOffsetY { get; set; }
    public float HeldOffsetZ { get; set; }
    public float HeldAttachmentScale { get; set; } = 0.22f;
    public int MaximumProjectiles { get; set; } = 128;
    public float ImpactVolume { get; set; } = 0.3f;
    public bool CustomHandlingSounds { get; set; } = false;

    public void Validate()
    {
        if (Damage is < 1 or > 500 || Health is < 1 or > 500 || RoundSeconds is < 15 or > 1800 || MaximumProjectiles is < 1 or > 512)
            throw new InvalidOperationException("Damage/Health must be 1..500, RoundSeconds 15..1800 and MaximumProjectiles 1..512.");
        Check(RefillDelay, 0.1f, 5, nameof(RefillDelay));
        Check(Radius, 1, 8, nameof(Radius));
        Check(Lifetime, 0.5f, 15, nameof(Lifetime));
        Check(ImpactVolume, 0, 1, nameof(ImpactVolume));
        Check(HeldModelScale, .05f, 2, nameof(HeldModelScale));
        Check(HeldAttachmentScale, .05f, 2, nameof(HeldAttachmentScale));
        Check(HeldOffsetX, -64, 64, nameof(HeldOffsetX));
        Check(HeldOffsetY, -64, 64, nameof(HeldOffsetY));
        Check(HeldOffsetZ, -64, 64, nameof(HeldOffsetZ));
        if (HeldAttachmentMode is < 0 or > 3) throw new InvalidOperationException("HeldAttachmentMode must be 0..3.");
        if (!HeldModel.StartsWith("models/", StringComparison.Ordinal) || !HeldModel.EndsWith(".vmdl", StringComparison.Ordinal) || HeldModel.Contains("..", StringComparison.Ordinal))
            throw new InvalidOperationException("HeldModel must be a precached models/... .vmdl path.");
    }

    private static void Check(float value, float min, float max, string name)
    {
        if (!float.IsFinite(value) || value < min || value > max)
            throw new InvalidOperationException($"{name} must be finite and between {min} and {max}.");
    }
}
