using Lunaria.Game.Player;
using Lunaria.Game.Resources;
using Msg;
using Xunit;

namespace Lunaria.Quest.Tests;

[Collection("quest-gameplay")]
public sealed class ChestTests(QuestGameplayFixture fixture)
{
    private const ulong Home = 100001001001;
    private const ulong FreeChest = 100005;
    private const ulong PatrolChest = 100001;
    private const ulong QuestChest = 102026;
    private const uint SealingQuest = 9021;
    private const ulong PickedChest = 103012;
    private const ulong DoorChest = 103041;
    private const uint DoorLock = 30013;
    private const ulong EnigmaChest = 103029;
    private const uint EnigmaQuest = 9017;

    private Player FarAway()
    {
        var player = new Player(1, fixture.Data);
        player.Account.Bind(1, "chests", "chests", player.UtcNow);
        player.Roles.Load([new(1, 1, 0, "tester", "", 0, true, 0, 0, 0, null)]);
        Assert.True(player.Roles.SetActive(1));
        player.GrantStarterState();
        player.Map.Load(Home, 0, [], [], (0, 0, 0));
        player.DrainGameplayChanges();
        return player;
    }

    private static PlacedChest Chest(Player player, ulong id) => player.Chests().Single(chest => chest.Placement.Id == id);

    private static SCCollectionDataNtf[] Updates(Player player) =>
        player.DrainGameplayChanges().OfType<SCCollectionDataNtf>().ToArray();

    [Fact]
    public void FreshSaveSplitsTheChestsByWhatBlocksThem()
    {
        var chests = FarAway().Chests();

        Assert.Equal(520, chests.Count);
        Assert.Equal(377, chests.Count(chest => chest.State == ChestState.Available));
        Assert.Equal(39, chests.Count(chest => chest.Seal == ChestSeal.Instance));
        Assert.Equal(104, chests.Count(chest => chest.State == ChestState.Sealed && chest.Seal != ChestSeal.Instance));
        Assert.All(chests, chest => Assert.Equal(chest.Seal == ChestSeal.None, chest.State == ChestState.Available));
        Assert.Equal([102000ul, 102025, 103041, 104010, 110006], chests
            .Where(chest => chest is { Seal: ChestSeal.Lock, Placement.CollectUnlockType: 0 }).Select(chest => chest.Placement.Id));
    }

    [Fact]
    public void CollectingEveryChestOpensOnlyTheUnsealedOnes()
    {
        var player = FarAway();
        var before = player.Chests();

        var result = player.CollectChests(before.Select(chest => chest.Placement.Id));

        Assert.Equal(before.Where(chest => chest.State == ChestState.Available).Select(chest => chest.Placement.Id), result.Collected);
        Assert.Equal(143, result.Skipped.Count);
        Assert.Contains(result.Deliveries, delivery => delivery.Acquired.Count > 0);
        var updates = Updates(player);
        Assert.Equal(377, updates.Sum(update => update.NtfList.Count));
        Assert.All(updates, update => Assert.InRange(update.NtfList.Count, 1, 100));
        Assert.Equal(before.Where(chest => chest.State == ChestState.Sealed), player.Chests().Where(chest => chest.State == ChestState.Sealed));
        Assert.All(result.Skipped, chest => Assert.False(player.Collections.Entries.ContainsKey(chest.Id)));
        Assert.Empty(player.CollectChests(result.Collected).Collected);
    }

    [Fact]
    public void ADistantChestPaysItsRewards()
    {
        var player = FarAway();
        Assert.NotEqual(0, player.Collect(FreeChest, ENU_COLLECTION_OP.EnCollectionOpCollect, player.UtcNow).Code);

        var result = player.CollectChests([FreeChest, FreeChest, 1]);

        Assert.Equal([FreeChest], result.Collected);
        Assert.Equal(1ul, Assert.Single(result.Skipped).Id);
        var rewards = Assert.Single(result.Deliveries).Acquired;
        Assert.Contains(rewards, reward => player.OwnedItemCount(reward.ItemId) >= reward.Count);
    }

    [Theory]
    [InlineData(QuestChest)]
    [InlineData(PickedChest)]
    [InlineData(DoorChest)]
    [InlineData(EnigmaChest)]
    public void AnOpenedSealLetsTheChestBeCollected(ulong id)
    {
        var player = FarAway();
        Assert.Empty(player.CollectChests([id]).Collected);
        Assert.Equal(EnmCollectionStatus.EcsCanCollect, player.CollectionData(FreeChest)!.Status);

        player.Tasks.Load([], [(TaskAssets.POIQuest, SealingQuest), (TaskAssets.POIQuest, EnigmaQuest)]);
        player.LockPicking.Load(player.LockPicking.Save with {
            CompletedLocks = [DoorLock, (uint)fixture.Data.Collections.WorldObject(PickedChest)!.UnlockParam[0]]
        });

        Assert.Equal(ChestState.Available, Chest(player, id).State);
        Assert.Equal([id], player.CollectChests([id]).Collected);
        Assert.Equal(ChestState.Collected, Chest(player, id).State);
    }

    [Theory]
    [InlineData(DoorChest)]
    [InlineData(EnigmaChest)]
    public void GatedChestsStillOpenForAPlayerStandingThere(ulong id)
    {
        var player = FarAway();
        var at = fixture.Data.Collections.WorldObject(id)!;
        player.Map.Load(at.BlockId, 0, [], [], ((int)at.PosX, (int)at.PosY, (int)at.PosZ));

        Assert.Equal(0, player.Collect(id, ENU_COLLECTION_OP.EnCollectionOpCollect, player.UtcNow).Code);
    }

    [Fact]
    public void ResetOnlyPutsCollectedChestsBack()
    {
        var player = FarAway();
        player.CollectChests([FreeChest]);
        player.DrainGameplayChanges();

        Assert.Equal([FreeChest], player.ResetChests([FreeChest, PatrolChest, 100002, 1]));

        var pushed = Assert.Single(Assert.Single(Updates(player)).NtfList);
        Assert.Equal((FreeChest, EnmCollectionStatus.EcsCanCollect), (pushed.UniqId, pushed.Status));
        Assert.Equal(ChestState.Sealed, Chest(player, PatrolChest).State);
        Assert.Equal([FreeChest], player.CollectChests([FreeChest]).Collected);
    }
}
