using System.Numerics;

namespace Snowball;

public static class Ballistics
{
    public static Vector3 Forward(float pitch, float yaw)
    {
        var p = pitch * MathF.PI / 180;
        var y = yaw * MathF.PI / 180;
        return new(MathF.Cos(p) * MathF.Cos(y), MathF.Cos(p) * MathF.Sin(y), -MathF.Sin(p));
    }

    public static (Vector3 Position, Vector3 Velocity) Step(Vector3 position, Vector3 velocity, float gravity, float seconds)
    {
        var acceleration = new Vector3(0, 0, -gravity);
        return (position + velocity * seconds + acceleration * (0.5f * seconds * seconds), velocity + acceleration * seconds);
    }

    public static bool CanDamage(int ownerTeam, int victimTeam, bool friendlyFire) =>
        ownerTeam is 2 or 3 && victimTeam is 2 or 3 && (friendlyFire || ownerTeam != victimTeam);
}
