using System.Globalization;
using Lunaria.Game.Player;
using Lunaria.Game.Resources;
using Lunaria.Game.Tasks;
using Lunaria.Game.World;
using Lunaria.GameServer.Net;
using Msg;

namespace Lunaria.GameServer.Admin;

/// <summary>
/// Admin requests that touch the player. They run in the session's event loop. Input is checked before the committed
/// operation starts, because a failure inside it closes the session.
/// </summary>
public static class AdminOperations
{
    private const int MaxItems = 100;
    private const int MaxChests = 1000;

    /// <summary>Limit for items that are added or opened one at a time. The client opens a reward screen for each.</summary>
    private const int MaxSingleUnits = 100;

    public static bool IsInWorld(Player player) => player.HasActiveRole && player.Map.Phase == MapPhase.Loaded;

    public static object Status(Player player) => new {
        player = player.HasActiveRole && player.Roles.Active() is { } role
            ? new {
                roleId = Text((ulong)role.Id), name = role.Name, level = player.Progress.TeamLevel,
                mapId = Text(player.Map.MapId), inWorld = IsInWorld(player)
            }
            : null
    };

    public static async Task<object> ListChestsAsync(NetContext ctx, Func<Player, Task> save)
    {
        IReadOnlyList<PlacedChest> chests = [];
        await CommitAsync(ctx, save, () => {
            chests = ctx.Player.Chests();
            return Task.CompletedTask;
        }).ConfigureAwait(false);

        return new {
            chests = chests.Select(chest => new {
                id = Text(chest.Placement.Id),
                kind = KindOf(chest.Placement.TemplateId, ctx.Assets),
                block = Text(chest.Placement.BlockId),
                x = (int)MathF.Round(chest.Placement.PosX),
                y = (int)MathF.Round(chest.Placement.PosY),
                z = (int)MathF.Round(chest.Placement.PosZ),
                state = chest.State.ToString().ToLowerInvariant(),
                seal = chest.Seal.ToString().ToLowerInvariant()
            }).ToArray()
        };
    }

    public static async Task<object> CollectChestsAsync(NetContext ctx, Func<Player, Task> save, IReadOnlyList<ulong> ids)
    {
        return await CollectAsync(ctx, save, () => ctx.Player.CollectChests(ids)).ConfigureAwait(false);
    }

    private static async Task<RemoteCollection<TId>> CollectAsync<TId>(
        NetContext ctx, Func<Player, Task> save, Func<RemoteCollection<TId>> collect)
    {
        var result = new RemoteCollection<TId>([], [], []);
        // The reward popups stay out on purpose: there would be one per object.
        await CommitAsync(ctx, save, () => {
            result = collect();
            return ctx.SettleServerTargetsAsync();
        }).ConfigureAwait(false);

        return result;
    }

    public static Task<object> ListCollectablesAsync(Player player) => Task.FromResult<object>(new {
        collectables = player.Collectables().Select(find => new {
            id = find.Id,
            kind = find.Kind.ToString().ToLowerInvariant(),
            item = find.Item,
            block = Text(find.Block),
            x = find.X,
            y = find.Y,
            z = find.Z,
            state = find.State.ToString().ToLowerInvariant()
        }).ToArray()
    });

    public static async Task<object> CollectCollectablesAsync(NetContext ctx, Func<Player, Task> save, IReadOnlyList<string> ids) =>
        await CollectAsync(ctx, save, () => ctx.Player.CollectCollectables(ids)).ConfigureAwait(false);

    public static object Missions(Player player, GameData assets)
    {
        var tasks = player.Tasks;
        var hunts = player.Hunts.Save;
        var cases = player.Cases.Finished.Where(id => assets.Cases.Get(id)?.MultiEnding != 0).ToHashSet();
        return new {
            // A hunt accepted again resets its quests, so its own record counts.
            finished = tasks.Finished.Where(task => IsMission(task.Type)).Order().Select(task => new[] { task.Type, task.Id })
                .Concat(hunts.Entries.Where(hunt => hunt.Completions > 0).Select(hunt => new[] { HuntMission, hunt.Id })).ToArray(),
            active = tasks.Processing.Where(task => IsMission(task.Key.Type)).Select(task => new {
                type = task.Key.Type, id = task.Key.Id,
                step = Math.Max(0, assets.Tasks.StepIndex(task.Key.Type, task.Key.Id, task.Value.CurrentStep.StepId)),
                steps = assets.Tasks.Steps(task.Key.Type, task.Key.Id).Count
            }).Concat(hunts.Entries.Where(hunt => hunt.Status == EnmHuntStatus.Accepted).Select(hunt => new {
                type = HuntMission, id = hunt.Id,
                step = assets.Hunts.Hunt(hunt.Id)!.StageIdList.IndexOf(hunt.Stage),
                steps = assets.Hunts.Hunt(hunt.Id)!.StageIdList.Count
            })).ToArray(),
            // An unlocked quest can still wait for another one. What the client reports is the player's to do, such as talking to someone.
            ready = tasks.PendingAcceptance.Where(task => IsMission(task.TaskType) && assets.TaskAcceptance.Get(task.TaskType, task.TaskId)!
                    .AcceptConditionIdList.All(id => assets.TaskAcceptance.ClientReport(id) || task.FinishedConditions.Contains(id))).Select(task => new[] { task.TaskType, task.TaskId })
                .Concat(hunts.Boards.SelectMany(board => board.Columns).Where(column => column.Hunt != 0 && column.RefreshAt == 0)
                    .Select(column => new[] { HuntMission, column.Hunt })).ToArray(),
            trueEndings = cases.Count == 0 ? [] : assets.Tasks.TaskIds(TaskAssets.QuestMain).Where(task => CasesOf(task, assets).Any(cases.Contains))
                .Order().ToArray()
        };
    }

    /// <summary>The mission type of a hunt of the bounty board, named by its hunt id. Its quests are not listed.</summary>
    private const uint HuntMission = 3;

    private static bool IsMission(uint type) => type is TaskAssets.QuestMain or TaskAssets.POIQuest;

    /// <summary>The cases a quest opens or moves on. The quest of an ending always moves its case on.</summary>
    private static IEnumerable<uint> CasesOf(uint task, GameData assets) =>
        assets.Tasks.Steps(TaskAssets.QuestMain, task).SelectMany(step => assets.Tasks.Actions(TaskAssets.QuestMain, step))
            .Select(action => assets.Tasks.Action(TaskAssets.QuestMain, action)!)
            .Where(action => (ServerTarget)action.ServerTargetType is ServerTarget.OpenCase or ServerTarget.AdvanceCaseStage)
            .Select(action => uint.TryParse(action.ServerParam1, out var id) ? id : 0);

    public static object Travel(Player player, TravelRequest request)
    {
        if (!ulong.TryParse(request.Map, NumberStyles.None, CultureInfo.InvariantCulture, out var map)
            || request is not { X: { } x, Y: { } y, Z: { } z })
            throw new AdminException(400, "Name the map and the position.");

        return player.ArmTravel(map, x, y, z) is { } reason
            ? throw new AdminException(409, reason)
            : new { seconds = (int)Player.TravelWindow.TotalSeconds };
    }

    public static object Describe<TId>(IReadOnlyList<RemoteCollection<TId>> parts) => new {
        collected = parts.SelectMany(part => part.Collected).Select(id => $"{id}").ToArray(),
        skipped = parts.SelectMany(part => part.Skipped).Select(skip => new { id = $"{skip.Id}", reason = skip.Reason }).ToArray(),
        rewards = Total(parts.SelectMany(part => part.Deliveries)
            .SelectMany(delivery => delivery.Acquired.Concat(delivery.Mailed).Concat(delivery.Deferred)))
    };

    public static async Task<object> ResetChestsAsync(NetContext ctx, Func<Player, Task> save, IReadOnlyList<ulong> ids)
    {
        IReadOnlyList<ulong> reset = [];
        await CommitAsync(ctx, save, () => {
            reset = ctx.Player.ResetChests(ids);
            return Task.CompletedTask;
        }).ConfigureAwait(false);

        return new { reset = reset.Select(Text).ToArray() };
    }

    public static async Task<object> GiveItemsAsync(NetContext ctx, Func<Player, Task> save, IReadOnlyList<ItemRequest?>? items)
    {
        var grants = CheckItems(ctx.Player, ctx.Assets, items);
        var delivery = RewardDelivery.Empty;
        await CommitAsync(ctx, save, async () => {
            delivery = ctx.Player.GrantRewards(grants, EnmItemReason.EnmItemChangeNormal);
            await ctx.NotifyAsync(delivery.Presentation).ConfigureAwait(false);
            await ctx.SettleServerTargetsAsync().ConfigureAwait(false);
        }).ConfigureAwait(false);

        return new { granted = Total(delivery.Acquired), mailed = Total(delivery.Mailed.Concat(delivery.Deferred)) };
    }

    public static IReadOnlyList<ItemGrant> CheckItems(Player player, GameData assets, IReadOnlyList<ItemRequest?>? items)
    {
        if (items is not { Count: > 0 and <= MaxItems })
            throw new AdminException(400, $"Choose between 1 and {MaxItems} items.");

        var grants = new List<ItemGrant>();
        var singleUnits = 0L;
        var now = player.UtcNow;

        foreach (var request in items)
        {
            if (request is null || assets.Items.Get(request.Id) is not { } item)
                throw new AdminException(400, $"There is no item with id {request?.Id ?? 0}.");

            if (grants.Any(grant => grant.ItemId == item.Id))
                throw new AdminException(400, $"Item {item.Id} is listed twice.");

            if (request.Count == 0 || request.Count > item.HoldLimit)
                throw new AdminException(400, $"The count of item {item.Id} must be between 1 and {item.HoldLimit}.");

            if (assets.Wanted.RunCurrencies.Contains(item.Id))
                throw new AdminException(400, $"Item {item.Id} only exists during a Wanted run and cannot be given.");

            if (item.TimeLimitType == ItemTimeLimitType.Absolute && assets.Inventory.Expiry(item, now) <= now.ToUnixTimeSeconds())
                throw new AdminException(400, $"Item {item.Id} expired on {item.AbsoluteExpireTime} and cannot be given.");

            // The bag converts expired stacks on its own and cannot hold a larger refund.
            if (item.ExchangeItem is [_, var refund] && ((ulong)player.InventoryCount(item.Id) + request.Count) * refund > uint.MaxValue)
                throw new AdminException(400, $"The count of item {item.Id} is too large to be converted when it expires.");

            if (item.AutoUse)
            {
                switch ((ItemUseType)item.UseType)
                {
                    case ItemUseType.AddBuffEffect when request.Count > 1:
                        throw new AdminException(400, $"Item {item.Id} takes effect at once. Give one at a time.");
                    case ItemUseType.AddDrop when item.Param is not [var pack, ..]
                                                  || assets.Drops.Bundle(pack).Count == 0 && !assets.DropTable.Exists(pack):
                        throw new AdminException(400, $"The server does not know what item {item.Id} contains, so it cannot be given.");
                    case ItemUseType.AddDrop or ItemUseType.AddEquipment or ItemUseType.AddMotive or ItemUseType.AddCharacter
                        or ItemUseType.AddSilverCreature:
                        singleUnits += request.Count;
                        break;
                }
            }

            grants.Add(new ItemGrant(item.Id, request.Count));
        }

        if (singleUnits > MaxSingleUnits)
            throw new AdminException(400,
                $"Give at most {MaxSingleUnits} characters, motives, equipment pieces, creatures and packs at a time.");

        return grants;
    }

    public static IReadOnlyList<string> CheckCollectableIds(IReadOnlyList<string?>? ids) =>
        ids is { Count: > 0 and <= MaxChests } && ids.All(id => !string.IsNullOrEmpty(id))
            ? ids!
            : throw new AdminException(400, $"Choose between 1 and {MaxChests} collectables.");

    public static IReadOnlyList<ulong> ParseChestIds(IReadOnlyList<string?>? ids)
    {
        if (ids is not { Count: > 0 and <= MaxChests })
            throw new AdminException(400, $"Choose between 1 and {MaxChests} chests.");

        return ids.Select(text => ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            ? id
            : throw new AdminException(400, "Every chest id must be a number in quotes.")).ToArray();
    }

    private static async Task CommitAsync(NetContext ctx, Func<Player, Task> save, Func<Task> operation)
    {
        try
        {
            await ctx.RunCommittedAsync(operation, save).ConfigureAwait(false);
        }
        catch (IOException) when (!ctx.PersistenceFaulted)
        {
            // The change is saved. Only the push failed, because the client has just disconnected.
        }
    }

    private static string KindOf(uint template, GameData assets) => template switch {
        301 => "mailbox",
        302 => "sky",
        304 or 6204 => "safe",
        203 => "mid",
        _ => assets.Collections.Get(template)?.CollectionCategory switch { 1 => "low", 2 => "mid", 3 => "high", _ => "other" }
    };

    private static object[] Total(IEnumerable<ItemGrant> grants) => grants.GroupBy(grant => grant.ItemId).OrderBy(group => group.Key)
        .Select(object (group) => new { id = group.Key, count = group.Sum(grant => (long)grant.Count) }).ToArray();

    private static string Text(ulong id) => id.ToString(CultureInfo.InvariantCulture);
}
