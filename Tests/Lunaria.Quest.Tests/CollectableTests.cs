using Lunaria.Game.Player;
using Lunaria.Game.Resources;
using Lunaria.Game.World;
using Msg;
using Xunit;

namespace Lunaria.Quest.Tests;

[Collection("quest-gameplay")]
public sealed class CollectableTests(QuestGameplayFixture fixture)
{
    private const ulong Home = 100001001001;
    private const ulong Neighbour = 100001001002;

    private Player InTheCity(TimeProvider? time = null)
    {
        var player = new Player(1, fixture.Data, time);
        player.Account.Bind(1, "finds", "finds", player.UtcNow);
        player.Roles.Load([new(1, 1, 0, "tester", "", 0, true, 0, 0, 0, null)]);
        Assert.True(player.Roles.SetActive(1));
        player.GrantStarterState();
        player.Map.Load(Home, 0, [], [], (0, 0, 0));
        Assert.True(player.EnterMap(0, 0).Ok);
        Assert.Equal(0, player.Map.FinishEnter());
        player.DrainGameplayChanges();
        return player;
    }

    [Fact]
    public void EveryKindIsListedWithoutChestsFoodAndCash()
    {
        var finds = InTheCity().Collectables();

        Assert.Equal([(CollectableKind.Artwork, 21), (CollectableKind.Record, 16), (CollectableKind.Writing, 59),
                (CollectableKind.Keepsake, 5), (CollectableKind.Package, 148), (CollectableKind.Gossip, 129), (CollectableKind.Gift, 36)],
            finds.GroupBy(find => find.Kind).OrderBy(group => group.Key).Select(group => (group.Key, group.Count())));
        Assert.Equal(6 + 38, finds.Count(find => find.State == ChestState.Sealed)); // quest objects, and gifts of districts not visited yet
        Assert.DoesNotContain(finds, find => find.State == ChestState.Collected);
        Assert.All(finds.Where(find => find.Kind is not (CollectableKind.Gossip or CollectableKind.Package)), find => Assert.NotEqual(0u, find.Item));
    }

    [Fact]
    public void CollectingEverythingLeavesQuestObjectsAlone()
    {
        var player = InTheCity();
        var before = player.Collectables();

        var result = player.CollectCollectables(before.Select(find => find.Id).Append("g1").Append("x"));

        Assert.Equal(before.Where(find => find.State == ChestState.Available).Select(find => find.Id), result.Collected);
        Assert.Equal(8 + 38, result.Skipped.Count);
        Assert.All(player.Collectables(), find => Assert.NotEqual(ChestState.Available, find.State));
        var writing = before.First(find => find is { Kind: CollectableKind.Writing, State: ChestState.Available });
        Assert.NotEqual(0u, player.OwnedItemCount(writing.Item));
        var pushed = player.DrainGameplayChanges();
        Assert.All(Assert.Single(pushed.OfType<SCUrbanMemoryGetData>()).ObserveCollectionList
            .Where(sign => before.Any(find => find.Id == $"g{sign.ObserveCfgId}")),
            sign => Assert.Equal(EnmObserveCollectibleState.EnmOcsFullyObserved, sign.ObserveState));
        Assert.DoesNotContain(pushed, message => message is SCAwardShowNtf);
        Assert.Empty(player.CollectCollectables(result.Collected).Collected);
        Assert.Empty(player.CollectCollectables(["100005"]).Collected);
    }

    [Fact]
    public void GiftsOfPassersByAreCollectedOnce()
    {
        const uint amuletQuest = 11425002, amulet = 21900016;
        const ulong boatTicketNpc = 611305002;
        string[] ids = [$"q{amuletQuest}", $"n{boatTicketNpc}"];
        var player = InTheCity();
        Collectable Find(string id) => player.Collectables().Single(find => find.Id == id);
        Assert.Equal(ids[..0], player.CollectCollectables(ids[..1]).Collected);

        player.Tasks.Load([(TaskAssets.POIQuest, amuletQuest, 0, [])], []);
        player.DrainGameplayChanges();
        Assert.Equal(new(ids[0], CollectableKind.Gift, amulet, 100001004002, 151672, 88591, 33592, ChestState.Available), Find(ids[0]));
        var owned = player.OwnedItemCount(amulet);

        Assert.Equal(ids, player.CollectCollectables(ids).Collected);

        Assert.Equal(owned + 1, player.OwnedItemCount(amulet));
        Assert.Equal(1u, player.OwnedItemCount(41031002));
        Assert.True(player.Tasks.IsFinished(TaskAssets.POIQuest, amuletQuest));
        Assert.All(ids, id => Assert.Equal(ChestState.Collected, Find(id).State));
        var pushed = player.DrainGameplayChanges();
        Assert.Contains(pushed.OfType<SCTaskProgressUpdateNtf>(), update => update.UpdateType == EnmTaskActionUpdateType.EtaskActionUpdateTypeFinish);
        Assert.Contains(Assert.Single(pushed.OfType<SCNpcInteractRecordGetData>()).Records, record => record.NpcId == boatTicketNpc);
        Assert.DoesNotContain(pushed, message => message is SCAwardShowNtf);
        Assert.Empty(player.CollectCollectables(ids).Collected);
    }

    [Fact]
    public void ReadingASignInTheGameStillShowsItsReward()
    {
        var player = InTheCity();
        Assert.Equal(0, player.ObserveMemory(1001004).Result);
        Assert.Contains(player.DrainGameplayChanges(), message => message is SCAwardShowNtf);
    }

    [Fact]
    public void AnArmedDestinationIsUsedOnceAndOnlyInTheSameWorld()
    {
        var clock = new Clock();
        var player = InTheCity(clock);
        Assert.Null(player.ArmTravel(Neighbour, 5000, 6000, 700));

        var dungeon = fixture.Data.Dungeons.Dungeon(200008)!.MapId;
        Assert.True(player.EnterMap(dungeon, 0).Ok);
        Assert.Equal(dungeon, player.Map.MapId);
        Assert.Equal(0, player.Map.FinishEnter());
        Assert.NotNull(player.ArmTravel(Neighbour, 0, 0, 0));
        // Unstuck inside the dungeon stays there.
        Assert.Equal(dungeon, player.EnterMap(0, 0).MapId);
        Assert.Equal(0, player.Map.FinishEnter());
        // Neither does the way back out use it.
        Assert.Equal(Home, player.EnterMap(Home, 0).MapId);
        Assert.Equal(0, player.Map.FinishEnter());

        Assert.Equal(Neighbour, player.EnterMap(0, 0).MapId);
        Assert.Equal((4880, 6000, 800), player.Map.Position);
        Assert.Equal(EnmBornPosType.EnmBornPosition, player.Map.BornPosType);
        Assert.Equal(0, player.Map.FinishEnter());
        Assert.True(player.Map.SyncPosition((1, 2, 3)));
        Assert.Equal(Neighbour, player.EnterMap(0, 0).MapId);
        Assert.Equal((1, 2, 3), player.Map.Position);
        Assert.Equal(0, player.Map.FinishEnter());

        Assert.Null(player.ArmTravel(Home, 9, 9, 9));
        clock.Now += Player.TravelWindow;
        Assert.Equal(Neighbour, player.EnterMap(0, 0).MapId);
        Assert.Equal((1, 2, 3), player.Map.Position);
    }

    [Fact]
    public void ImpossibleDestinationsAreRefused()
    {
        var player = InTheCity();
        Assert.NotNull(player.ArmTravel(1, 0, 0, 0));
        Assert.NotNull(player.ArmTravel(Home, double.NaN, 0, 0));
        Assert.NotNull(player.ArmTravel(Home, 0, double.PositiveInfinity, 0));
        Assert.Equal(0, player.Map.PrepareQuestSpawn(new(Home, 1, 1, 1, 0, 0, 0)));
        Assert.NotNull(player.ArmTravel(Home, 0, 0, 0));
        Assert.Null(player.ArmTravel(Neighbour, 0, 0, 0));
        Assert.True(player.EnterMap(0, 0).Ok);
        Assert.NotNull(player.ArmTravel(Neighbour, 0, 0, 0));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
