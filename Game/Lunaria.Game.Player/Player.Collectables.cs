using Lunaria.Game.Resources;
using Msg;

namespace Lunaria.Game.Player;

/// <summary>A one-time find in the open city. Only an available one can be collected by the admin API.</summary>
public sealed record Collectable(string Id, CollectableKind Kind, uint Item, ulong Block, int X, int Y, int Z, ChestState State);

/// <summary>Artworks, records, writings, keepsakes, lost packages, Streetside Gossip and gifts of passers-by for the admin API.</summary>
public sealed partial class Player
{
    private const char GossipPrefix = 'g';
    private const char GiftQuestPrefix = 'q';
    private const char GiftNpcPrefix = 'n';

    public IReadOnlyList<Collectable> Collectables() => [
        .. assets.Collections.Collectables.Where(find => assets.Maps.IsOpenWorld(find.Placement.BlockId)).Select(ToCollectable),
        .. assets.Maps.Observations.Where(sign => assets.Maps.IsOpenWorld(sign.MapId) && assets.Memories.Observation(sign.Id) is not null).Select(ToGossip),
        .. assets.StreetGifts.Gifts.Select(ToCollectable)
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

    private Collectable ToCollectable(StreetGift gift)
    {
        // The first visit to a district starts the quests of its passers-by.
        var (id, state) = gift.Quest != 0
            ? ($"{GiftQuestPrefix}{gift.Quest}", Tasks.IsFinished(TaskAssets.POIQuest, gift.Quest) ? ChestState.Collected
                : Tasks.IsProcessing(TaskAssets.POIQuest, gift.Quest) ? ChestState.Available : ChestState.Sealed)
            : ($"{GiftNpcPrefix}{gift.Npc}", Memories.InteractionState(gift.Npc) == EnmNpcInteractRecordState.Finished
                ? ChestState.Collected : ChestState.Available);
        return new(id, gift.Kind, gift.Item, gift.Block, gift.X, gift.Y, gift.Z, state);
    }

    public RemoteCollection<string> CollectCollectables(IEnumerable<string> ids)
    {
        using var operationTime = BeginOperation();
        var finds = Collectables().ToDictionary(find => find.Id);
        var result = CollectRemotely(ids, id => finds.GetValueOrDefault(id) switch {
            null => "There is no collectable with this id.",
            { State: ChestState.Collected } => "This is already collected.",
            { State: ChestState.Sealed } when id[0] == GiftQuestPrefix => "This passer-by appears after your first visit to the district.",
            { State: ChestState.Sealed } => "A quest needs this, so it is not collected.",
            _ => null
        }, id => id[0] switch {
            GossipPrefix => ReadGossip(uint.Parse(id.AsSpan(1))),
            GiftQuestPrefix => FinishGiftQuest(uint.Parse(id.AsSpan(1))),
            GiftNpcPrefix => TakeNpcGift(ulong.Parse(id.AsSpan(1))),
            _ => CollectObject(ulong.Parse(id))
        });

        // The client takes this unasked and updates the state of every sign.
        if (result.Collected.Any(id => id[0] == GossipPrefix)) _changes.Add(UrbanMemoryData());
        if (result.Collected.Any(id => id[0] == GiftNpcPrefix)) _changes.Add(NpcInteractionData());
        return result;
    }

    private (int Code, RewardDelivery Delivery, OneCollectionData? Update) ReadGossip(uint id)
    {
        var (reply, delivery) = Observe(id);
        return (reply.Result, delivery, null);
    }

    private (int Code, RewardDelivery Delivery, OneCollectionData? Update) FinishGiftQuest(uint quest)
    {
        var delivery = RewardDelivery.Empty;

        // Step by step, because the client only accepts the next step of a quest.
        foreach (var action in assets.Tasks.Steps(TaskAssets.POIQuest, quest).SelectMany(step => assets.Tasks.Actions(TaskAssets.POIQuest, step)))
        {
            var (code, outcome) = ReportTaskAction(TaskAssets.POIQuest, action, 1);
            if (code != 0) return (code, delivery, null);

            delivery = outcome!.Delivery;
            foreach (var message in outcome.AllNotifications.Except(delivery.Presentation)) _changes.Add(message);
        }

        return (0, delivery, null);
    }

    private (int Code, RewardDelivery Delivery, OneCollectionData? Update) TakeNpcGift(ulong npc)
    {
        if (Memories.InteractionState(npc) == EnmNpcInteractRecordState.Invalid
            && Interact(new() { NpcId = npc, InteractState = EnmNpcInteractRecordState.Started }).Reply is { Result: not 0 } refused)
            return (refused.Result, RewardDelivery.Empty, null);

        var (reply, delivery) = Interact(new() { NpcId = npc, InteractState = EnmNpcInteractRecordState.Finished });
        return (reply.Result, delivery, null);
    }
}
