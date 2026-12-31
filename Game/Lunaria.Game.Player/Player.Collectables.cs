using Lunaria.Game.Resources;
using Msg;

namespace Lunaria.Game.Player;

/// <summary>A one-time find in the open city. Only an available one can be collected by the admin API.</summary>
public sealed record Collectable(string Id, CollectableKind Kind, uint Item, ulong Block, int X, int Y, int Z, ChestState State);

/// <summary>Artworks, records, writings, keepsakes, lost packages and Streetside Gossip for the admin API.</summary>
public sealed partial class Player
{
    private const char GossipPrefix = 'g';

    public IReadOnlyList<Collectable> Collectables() => [
        .. assets.Collections.Collectables.Where(find => assets.Maps.IsOpenWorld(find.Placement.BlockId)).Select(ToCollectable),
        .. assets.Maps.Observations.Where(sign => assets.Maps.IsOpenWorld(sign.MapId) && assets.Memories.Observation(sign.Id) is not null).Select(ToGossip)
    ];

    private Collectable ToCollectable(PlacedCollectable find)
    {
        var at = find.Placement;
        var state = Collections.Get(at.Id)!.Status switch {
            EnmCollectionStatus.EcsCollected or EnmCollectionStatus.EcsDestroyed => ChestState.Collected,
            EnmCollectionStatus.EcsCanCollect when !find.ForQuest => ChestState.Available,
            _ => ChestState.Sealed
        };
        return new($"{at.Id}", find.Kind, find.Item, at.BlockId,
            (int)MathF.Round(at.PosX), (int)MathF.Round(at.PosY), (int)MathF.Round(at.PosZ), state);
    }

    private Collectable ToGossip((uint Id, ulong MapId, (int X, int Y, int Z) At) sign)
    {
        var seen = Memories.Observed(sign.Id) == EnmObserveCollectibleState.EnmOcsFullyObserved;
        return new($"{GossipPrefix}{sign.Id}", CollectableKind.Gossip, 0, sign.MapId, sign.At.X, sign.At.Y, sign.At.Z,
            seen ? ChestState.Collected : ChestState.Available);
    }

    public RemoteCollection<string> CollectCollectables(IEnumerable<string> ids)
    {
        using var operationTime = BeginOperation();
        var finds = Collectables().ToDictionary(find => find.Id);
        var result = CollectRemotely(ids, id => finds.GetValueOrDefault(id) switch {
            null => "There is no collectable with this id.",
            { State: ChestState.Collected } => "This is already collected.",
            { State: ChestState.Sealed } => "A quest needs this, so it is not collected.",
            _ => null
        }, id => id[0] == GossipPrefix ? ReadGossip(uint.Parse(id.AsSpan(1))) : CollectObject(ulong.Parse(id)));

        // The client takes this unasked and updates the state of every sign.
        if (result.Collected.Any(id => id[0] == GossipPrefix)) _changes.Add(UrbanMemoryData());
        return result;
    }

    private (int Code, RewardDelivery Delivery, OneCollectionData? Update) ReadGossip(uint id)
    {
        var (reply, delivery) = Observe(id);
        return (reply.Result, delivery, null);
    }
}
