using Lunaria.Game.Resources;
using Lunaria.Game.Resources.Tables;
using Msg;

namespace Lunaria.Game.Player;

public enum ChestSeal
{
    None,
    Quest,
    Patrol,
    Lock,
    Instance
}

public enum ChestState
{
    Available,
    Sealed,
    Collected
}

/// <summary>A chest placed in the world. An available one can be collected, whatever sealed it before.</summary>
public sealed record PlacedChest(PWorldCollectObjTable Placement, ChestSeal Seal, ChestState State);

public sealed record RemoteCollection<TId>(
    IReadOnlyList<TId> Collected,
    IReadOnlyList<(TId Id, string Reason)> Skipped,
    IReadOnlyList<RewardDelivery> Deliveries
);

/// <summary>Chest tools of the admin API. Quest gates, doors and separate maps only matter here, not to in-game collection.</summary>
public sealed partial class Player
{
    private const int CollectionUpdateBatch = 100;

    public IReadOnlyList<PlacedChest> Chests()
    {
        using var operationTime = BeginOperation();
        var placed = assets.Collections.Chests.ToArray();

        if (UnlockCollections(placed) is { } opened)
            _changes.Add(opened);

        return placed.Select(ToChest).ToArray();
    }

    private PlacedChest ToChest(PWorldCollectObjTable row)
    {
        var door = assets.Collections.DoorOf(row);
        var gate = assets.Collections.EnigmaGateOf(row.Id);
        var seal = !assets.Maps.IsOpenWorld(row.BlockId) ? ChestSeal.Instance : row.CollectUnlockType switch {
            CollectUnlockType.BattleWin => ChestSeal.Patrol,
            CollectUnlockType.TaskStepFinish => ChestSeal.Quest,
            CollectUnlockType.LockPicking => ChestSeal.Lock,
            _ => door is not null ? ChestSeal.Lock : gate != 0 ? ChestSeal.Quest : ChestSeal.None
        };
        var status = Collections.Get(row.Id)!.Status;
        var state = status is EnmCollectionStatus.EcsCollected or EnmCollectionStatus.EcsDestroyed ? ChestState.Collected
            : status != EnmCollectionStatus.EcsCanCollect || seal == ChestSeal.Instance
              || door is not null && !MeetsUnlockCondition(door)
              || gate != 0 && !Tasks.IsFinished(TaskAssets.POIQuest, gate) ? ChestState.Sealed
            : ChestState.Available;

        return new PlacedChest(row, seal, state);
    }

    public RemoteCollection<ulong> CollectChests(IEnumerable<ulong> ids)
    {
        using var operationTime = BeginOperation();
        var chests = Chests().ToDictionary(chest => chest.Placement.Id);
        return CollectRemotely(ids, id => SkipReason(chests.GetValueOrDefault(id)), CollectObject);
    }

    private (int Code, RewardDelivery Delivery, OneCollectionData? Update) CollectObject(ulong id)
    {
        var (code, outcome) = Collect(id, ENU_COLLECTION_OP.EnCollectionOpCollect, UtcNow, remote: true);
        return (code, outcome?.Delivery ?? RewardDelivery.Empty, outcome?.Item);
    }

    private RemoteCollection<TId> CollectRemotely<TId>(
        IEnumerable<TId> ids,
        Func<TId, string?> skipReason,
        Func<TId, (int Code, RewardDelivery Delivery, OneCollectionData? Update)> collect
    )
    {
        var collected = new List<TId>();
        var updates = new List<OneCollectionData>();
        var skipped = new List<(TId, string)>();
        var deliveries = new List<RewardDelivery>();

        foreach (var id in ids.Distinct())
        {
            if (skipReason(id) is { } reason)
            {
                skipped.Add((id, reason));
                continue;
            }

            var (code, delivery, update) = collect(id);

            if (code != 0)
            {
                skipped.Add((id, $"The game rules refused to collect this (code {code})."));
                continue;
            }

            collected.Add(id);
            deliveries.Add(delivery);
            if (update is not null) updates.Add(update);
        }

        QueueCollectionUpdates(updates);
        return new RemoteCollection<TId>(collected, skipped, deliveries);
    }

    /// <summary>Puts collected chests back. Other chests keep their state, sealed or not.</summary>
    public IReadOnlyList<ulong> ResetChests(IEnumerable<ulong> ids)
    {
        using var operationTime = BeginOperation();
        var chests = assets.Collections.Chests.Select(row => row.Id).ToHashSet();
        var reset = ids.Distinct().Where(id => chests.Contains(id) && Collections.Reset(id, UtcNow)).ToArray();
        QueueCollectionUpdates(reset.Select(id => CollectionData(id)!));
        return reset;
    }

    private void QueueCollectionUpdates(IEnumerable<OneCollectionData> objects)
    {
        foreach (var batch in objects.Chunk(CollectionUpdateBatch))
            _changes.Add(new SCCollectionDataNtf { NtfList = { batch } });
    }

    private static string? SkipReason(PlacedChest? chest) => chest switch {
        null => "There is no chest with this id.",
        { State: ChestState.Available } => null,
        { State: ChestState.Collected } => "This chest is already collected.",
        { Seal: ChestSeal.Instance } => "This chest is on a separate map, not in the open city.",
        { Seal: ChestSeal.Quest } => "This chest is sealed by a quest you have not finished.",
        { Seal: ChestSeal.Patrol } => "This chest is guarded by a patrol you have not defeated.",
        { Seal: ChestSeal.Lock } => "This chest is behind a lock you have not picked.",
        _ => "This chest is sealed."
    };
}
