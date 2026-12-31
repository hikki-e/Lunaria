using Lunaria.Common.Tracking;
using Lunaria.Game.Resources;
using Lunaria.Game.World;

namespace Lunaria.Game.Player;

public sealed partial class Player
{
    public static readonly TimeSpan TravelWindow = TimeSpan.FromMinutes(2);

    /// <summary>Largest coordinate accepted, 100 km from the origin. No level comes near it.</summary>
    private const double MaxCoordinate = 1e7;
    private const int TravelLift = 100;
    private const int TravelGap = 120;

    [Untracked] private (TaskSpawnPoint Spawn, DateTimeOffset Until)? _travel;

    /// <summary>
    /// Arms a destination for the admin API. The client ignores a position it did not ask for, but the Unstuck button of
    /// its menu asks to enter the current map again, and that request then gets this position.
    /// </summary>
    /// <returns>Why the player cannot travel there, or null.</returns>
    public string? ArmTravel(ulong mapId, double x, double y, double z)
    {
        if (Map.Phase != MapPhase.Loaded) return "The player is still loading into the world.";
        if (Battles.Current is not null) return "Finish the fight first.";
        if (!assets.Maps.IsOpenWorld(Map.MapId)) return "Go back to the open city first.";
        if (!assets.Maps.IsOpenWorld(mapId) || !assets.Maps.ShareLevel(Map.MapId, mapId)) return "This place is not in the open city.";
        if (Map.PreparedSpawn?.MapId == mapId) return "A quest is about to move the player there. Continue the quest first.";
        // Also refuses NaN.
        if (!(Math.Abs(x) <= MaxCoordinate && Math.Abs(y) <= MaxCoordinate && Math.Abs(z) <= MaxCoordinate))
            return "The position is not valid.";

        // shortcut: always arrives on the -X side facing the object, use the free side once in-game tests show walls there.
        _travel = (new(mapId, (int)x - TravelGap, (int)y, (int)z + TravelLift, 0, 0, 0), UtcNow + TravelWindow);
        return null;
    }

    /// <summary>The armed destination, if this map request stays in the same open world. A dungeon entry never gets it.</summary>
    private TaskSpawnPoint? TakeTravel(ulong requestedMap)
    {
        if (_travel is not var (spawn, until)) return null;

        if (UtcNow >= until)
        {
            _travel = null;
            return null;
        }

        if (!assets.Maps.ShareLevel(Map.SpawnMap, spawn.MapId) || !assets.Maps.ShareLevel(requestedMap, spawn.MapId)
                                                             || Map.PreparedSpawn?.MapId == spawn.MapId)
            return null;

        _travel = null;
        return spawn;
    }
}
