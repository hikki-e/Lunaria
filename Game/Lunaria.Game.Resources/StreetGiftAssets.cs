using Lunaria.Game.Resources.Tables;

namespace Lunaria.Game.Resources;

/// <summary>A one-time present of a passer-by: the reward of a quest without a title, or of an NPC. The other id is 0.</summary>
public sealed record StreetGift(uint Quest, ulong Npc, CollectableKind Kind, uint Item, ulong Block, int X, int Y, int Z);

/// <summary>Presents that are no placed objects. Papers count as writings.</summary>
public sealed class StreetGiftAssets
{
    private const int ReachPlaceTarget = 1;
    private const int TalkTarget = 12;

    public StreetGiftAssets(GameData data)
    {
        var placed = data.PWorldCollectObjTable.Values.Where(row => data.Maps.IsOpenWorld(row.BlockId)).ToArray();

        StreetGift? OfQuest(uint quest)
        {
            var targets = data.Tasks.Steps(TaskAssets.POIQuest, quest).SelectMany(step => data.Tasks.Actions(TaskAssets.POIQuest, step))
                .Select(action => data.Tasks.Action(TaskAssets.POIQuest, action)!).ToArray();

            if (targets is not [{ TargetType: ReachPlaceTarget } place, { TargetType: TalkTarget }])
                return null;

            var (x, y, z) = FVectorText.Parse(place.ClientParam1, "P_TaskActions_POIQuest.json");
            // The quest only names the whole city, so the nearest placed object tells the district.
            var block = placed.MinBy(row => Math.Pow(row.PosX - x, 2) + Math.Pow(row.PosY - y, 2) + Math.Pow(row.PosZ - z, 2))!.BlockId;
            return Of(quest, 0, data.Tasks.RewardDrop(TaskAssets.POIQuest, quest), block, (x, y, z));
        }

        StreetGift? Of(uint quest, ulong npc, uint drop, ulong block, (int X, int Y, int Z) at) =>
            data.SystemDrops.FixedRewards(drop) is [var first, ..]
                ? new(quest, npc, CollectionAssets.IsWriting(data.Items.Get(first.ItemId)?.ShowType) ? CollectableKind.Writing : CollectableKind.Gift,
                    first.ItemId, block, at.X, at.Y, at.Z)
                : null;

        Gifts = data.Tasks.TaskIds(TaskAssets.POIQuest).Order().Select(OfQuest)
            .Concat(data.PNpcInteractDispatchTable.Values.Where(row => row.DropId != 0).OrderBy(row => row.Id)
                .Select(row => data.Maps.NpcPlace(row.Id) is { } place ? Of(0, row.Id, row.DropId, place.MapId, place.At) : null))
            .OfType<StreetGift>().ToArray();
    }

    public IReadOnlyList<StreetGift> Gifts { get; }
}
