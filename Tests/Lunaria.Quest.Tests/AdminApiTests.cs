using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Threading.Channels;
using Google.Protobuf;
using Lunaria.Game.Player;
using Lunaria.Game.Player.Auth;
using Lunaria.Game.Player.Persistence;
using Lunaria.Game.Player.Persistence.Entities;
using Lunaria.Game.Player.Persistence.Saves;
using Lunaria.Game.World;
using Lunaria.GameServer;
using Lunaria.GameServer.Admin;
using Lunaria.GameServer.Net;
using Lunaria.GameServer.Services;
using Lunaria.Silver;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Msg;
using Xunit;

namespace Lunaria.Quest.Tests;

/// <summary>The admin API over HTTP, against a real session event loop and a save database on disk.</summary>
[Collection("quest-gameplay")]
public sealed class AdminApiTests(QuestGameplayFixture fixture) : IAsyncLifetime
{
    private const string Token = "secret";
    private const ulong FreeChest = 100005;
    private const ulong PatrolChest = 100001;

    private readonly string _folder = Directory.CreateTempSubdirectory("lunaria-admin").FullName;
    private readonly GameServerOptions _options = new() { AdminPort = FreePort(), AdminToken = Token };
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<byte[]> _outbound = Channel.CreateUnbounded<byte[]>();
    private readonly Pipe _client = new();
    private readonly AesSession _aes = new(new byte[16]);
    private readonly HttpClient _http = new();
    private ServiceProvider _services = null!;
    private AdminService _admin = null!;
    private Task _session = Task.CompletedTask;

    private GameServerRuntime Runtime => _services.GetRequiredService<GameServerRuntime>();

    public async Task InitializeAsync()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContextFactory<GameDbContext>(db =>
            db.UseSqlite($"Data Source={Path.Combine(_folder, "save.db")};Pooling=False"));
        services.AddSingleton(fixture.Data);
        services.AddSingleton(_options);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IAuthenticator, TrustAllAuthenticator>();
        foreach (var type in new[] {
                     typeof(GameServerRuntime), typeof(Router), typeof(ConnectionGate), typeof(SessionClock), typeof(GameServerMetrics),
                     typeof(ClientSession), typeof(AccountRepository), typeof(RoleRepository), typeof(CharacterRepository),
                     typeof(MotiveRepository), typeof(GuideRepository), typeof(MailRepository), typeof(RoleSaveRepository),
                     typeof(RoleStateStore), typeof(RoleSessionService), typeof(ProfileRepository), typeof(BattleLogRepository),
                     typeof(ChatRepository), typeof(SocialRepository), typeof(ChatService), typeof(SocialViews),
                     typeof(FriendDiscoveryRepository), typeof(FriendDiscoveryService), typeof(AdminService)
                 })
            services.AddSingleton(type);
        _services = services.BuildServiceProvider();

        await using (var db = await Runtime.Db.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            db.Accounts.Add(new Account { Id = 1, AccountKey = "admin", Userid = "admin" });
            db.Roles.Add(new Role { Id = 1, AccountId = 1, Slot = 1, Name = "Tester", Gender = (int)EnmGender.Male, Initialized = true });
            await db.SaveChangesAsync();
        }

        _http.BaseAddress = new Uri($"http://127.0.0.1:{_options.AdminPort}/");
        _http.DefaultRequestHeaders.Add("X-Admin-Token", Token);
        _admin = _services.GetRequiredService<AdminService>();
        await _admin.StartAsync(default);
    }

    public async Task DisposeAsync()
    {
        await _stop.CancelAsync();
        await _session.WaitAsync(TimeSpan.FromSeconds(10));
        await _admin.StopAsync(default);
        _http.Dispose();
        await _services.DisposeAsync();
        Directory.Delete(_folder, true);
    }

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    /// <summary>Runs the session's event loop and signs a role in through it, as a client would.</summary>
    private async Task EnterWorldAsync()
    {
        var established = new EstablishedSession(_aes, 1, 2, 0);
        var udp = Runtime.UdpSessions.Bind(1, 2, 0);
        var loop = typeof(ClientSession).GetMethod("RunEventLoopAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var reader = new FrameReader(_client.Reader.AsStream());
        _session = (Task)loop.Invoke(_services.GetRequiredService<ClientSession>(), [
            reader, established, 1ul, _outbound, Channel.CreateBounded<PlayerNotification>(8), udp, _stop.Token
        ])!;

        var handle = await WaitForSessionAsync();
        await handle.RequestAsync((ctx, _) => {
            ctx.Player.Map.Load(100001001001, 0, [], [], (0, 0, 0));
            typeof(MapManager).GetProperty(nameof(MapManager.Phase))!.SetValue(ctx.Player.Map, MapPhase.Loaded);
            return Task.FromResult<object>(true);
        }, TimeSpan.FromSeconds(10));
        while (_outbound.Reader.TryRead(out _)) { }
    }

    private async Task<PlayerHandle> WaitForSessionAsync()
    {
        var codec = new SessionCodec(_aes);
        await SendAsync(codec, EClientServerCmds.CsAccountLogin, new CSAccountLogin { Userid = ByteString.CopyFromUtf8("admin") });
        await SendAsync(codec, EClientServerCmds.CsRoleLogin, new CSRoleLogin { RoleId = 1 });

        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (Runtime.Sessions.FirstInGame() is { } handle) return handle;
            Assert.False(_session.IsCompleted, _session.Exception?.ToString());
            await Task.Delay(50);
        }

        throw new TimeoutException("the role did not sign in");
    }

    private async Task SendAsync(SessionCodec codec, EClientServerCmds command, IMessage body) =>
        await _client.Writer.WriteAsync(codec.DataFrame(new CSMsgPkg {
            Head = new CSMsgHead { Cmd = (uint)command }, Body = body.ToByteString()
        }.ToByteArray()));

    private IReadOnlyList<CSMsgPkg> Pushed()
    {
        var packets = new List<CSMsgPkg>();

        while (_outbound.Reader.TryRead(out var bytes))
        {
            using var reader = new FrameReader(new MemoryStream(bytes));
            if (Incoming.Decode(reader.NextFrameAsync(default).GetAwaiter().GetResult()!) is Incoming.Data data)
                packets.Add(CSMsgPkg.Parser.ParseFrom(data.Decrypt(_aes)));
        }

        return packets;
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(string path, object body)
    {
        using var response = await _http.PostAsJsonAsync(path, body);
        return (response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>());
    }

    private static string[] Ids(JsonElement body, string list) =>
        body.GetProperty(list).EnumerateArray().Select(id => id.GetString()!).ToArray();

    [Theory]
    [InlineData(0, Token)]
    [InlineData(1, "")]
    public async Task StaysOffWithoutAPortAndAToken(int usePort, string token)
    {
        var port = FreePort();
        using var admin = new AdminService(new GameServerOptions { AdminPort = usePort * port, AdminToken = token }, Runtime,
            NullLogger<AdminService>.Instance);

        await admin.StartAsync(default);

        await admin.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, new GameServerOptions().AdminPort);
        await admin.StopAsync(default);
    }

    [Fact]
    public async Task RejectsAMissingOrWrongToken()
    {
        foreach (var token in new[] { null, "", "secreT", "secret2" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "status");
            using var http = new HttpClient { BaseAddress = _http.BaseAddress };
            if (token is not null) request.Headers.TryAddWithoutValidation("X-Admin-Token", token);
            using var response = await http.SendAsync(request);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
    }

    [Fact]
    public async Task WithNobodyOnlineOnlyStatusAndBackupWork()
    {
        Assert.Equal("""{"player":null}""", await _http.GetStringAsync("status"));
        Assert.Equal(HttpStatusCode.Conflict, (await _http.GetAsync("chests")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync("items", new { items = new[] { new { id = 1, count = 1 } } })).Status);

        var path = Path.Combine(_folder, "copy's.db");
        var (status, body) = await PostAsync("backup", new { path });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(new FileInfo(path).Length, body.GetProperty("bytes").GetInt64());
        var options = new DbContextOptionsBuilder<GameDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options;
        await using (var copy = new GameDbContext(options))
            Assert.Equal("Tester", (await copy.Roles.SingleAsync()).Name);

        var before = await File.ReadAllBytesAsync(path);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync("backup", new { path })).Status);
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync("backup", new { path = "relative.db" })).Status);
    }

    [Fact]
    public async Task ChestsAreCollectedSavedAndReset()
    {
        await EnterWorldAsync();
        var player = (await _http.GetFromJsonAsync<JsonElement>("status")).GetProperty("player");
        Assert.Equal(("1", "Tester", "100001001001", true), (player.GetProperty("roleId").GetString(), player.GetProperty("name").GetString(),
            player.GetProperty("mapId").GetString(), player.GetProperty("inWorld").GetBoolean()));

        var chests = (await _http.GetFromJsonAsync<JsonElement>("chests")).GetProperty("chests").EnumerateArray().ToArray();
        Assert.Equal(520, chests.Length);
        Assert.Equal(377, chests.Count(chest => chest.GetProperty("state").GetString() == "available"));
        Assert.Equal(39, chests.Count(chest => chest.GetProperty("seal").GetString() == "instance"));
        var instance = chests.First(chest => chest.GetProperty("seal").GetString() == "instance").GetProperty("id").GetString()!;

        var free = FreeChest.ToString();
        var sealedChest = PatrolChest.ToString();
        var (status, body) = await PostAsync("chests/collect", new { ids = new[] { free, sealedChest, instance } });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal([free], Ids(body, "collected"));
        Assert.Equal([sealedChest, instance], body.GetProperty("skipped").EnumerateArray().Select(chest => chest.GetProperty("id").GetString()));
        Assert.NotEqual(0, body.GetProperty("rewards").GetArrayLength());
        var pushed = Pushed();
        Assert.Contains(pushed, packet => packet.Head.Cmd == (uint)EClientServerCmds.ScCollectionDataNtf);
        Assert.DoesNotContain(pushed, packet => packet.Head.Cmd == (uint)EClientServerCmds.ScAwardShowNtf);
        await using (var db = await Runtime.Db.CreateDbContextAsync())
            Assert.NotEmpty(await db.RoleSaves.ToListAsync());

        Assert.Equal([free], Ids((await PostAsync("chests/reset", new { ids = new[] { free, sealedChest, instance } })).Body, "reset"));
        Assert.Equal([free], Ids((await PostAsync("chests/collect", new { ids = new[] { free } })).Body, "collected"));
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync("chests/collect", new { ids = new[] { "-1" } })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync("chests/collect", new { })).Status);
    }

    [Fact]
    public async Task CollectablesAreListedAndCollected()
    {
        await EnterWorldAsync();
        var finds = (await _http.GetFromJsonAsync<JsonElement>("collectables")).GetProperty("collectables").EnumerateArray().ToArray();
        var writing = finds.First(find => find.GetProperty("kind").GetString() == "writing"
                                          && find.GetProperty("state").GetString() == "available").GetProperty("id").GetString()!;

        var (status, body) = await PostAsync("collectables/collect", new { ids = new[] { writing, "g1001004", "100005" } });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal([writing, "g1001004"], Ids(body, "collected"));
        Assert.Equal("100005", Assert.Single(body.GetProperty("skipped").EnumerateArray()).GetProperty("id").GetString());
        var pushed = Pushed();
        Assert.Contains(pushed, packet => packet.Head.Cmd == (uint)EClientServerCmds.ScCollectionDataNtf);
        Assert.Contains(pushed, packet => packet.Head.Cmd == (uint)EClientServerCmds.ScUrbanMemoryGetData);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync("collectables/collect", new { ids = new[] { "" } })).Status);
    }

    [Fact]
    public async Task MissionsShowTheQuestState()
    {
        await EnterWorldAsync();
        await OnPlayerAsync(player => {
            player.Tasks.Load([(1, 11001, fixture.Data.Tasks.Steps(1, 11001)[1], [])], [(2, 1001)]);
            Assert.True(player.Cases.OpenCase(2006, player.UtcNow));
            player.Cases.Load([player.Cases.States[2006] with {
                EndingPhases = [(uint)(fixture.Data.Cases.Stages.First(stage => stage is { CaseId: 2006, EndingType: Lunaria.Game.Resources.Tables.CaseEndingType.Real }).Id)]
            }]);
        });

        var missions = await _http.GetFromJsonAsync<JsonElement>("missions");

        Assert.Equal("[[2,1001]]", missions.GetProperty("finished").GetRawText());
        var active = Assert.Single(missions.GetProperty("active").EnumerateArray());
        Assert.Equal((1, 11001, 1, fixture.Data.Tasks.Steps(1, 11001).Count), (active.GetProperty("type").GetInt32(), active.GetProperty("id").GetInt32(),
            active.GetProperty("step").GetInt32(), active.GetProperty("steps").GetInt32()));
        Assert.Equal(0, missions.GetProperty("ready").GetArrayLength());
        var endings = missions.GetProperty("trueEndings").EnumerateArray().Select(id => id.GetInt32()).ToArray();
        Assert.Contains(80501, endings);
        Assert.Contains(80505, endings);
        Assert.DoesNotContain(80401, endings);
    }

    /// <summary>Between Meals unlocks Out of the Downpour, which also needs the true ending of The Resurrection Mystery.</summary>
    [Fact]
    public async Task AnUnlockedQuestIsNotReadyWhileItWaitsForAnother()
    {
        await EnterWorldAsync();

        Assert.Contains("[1,80501]", await ReadyAsync(11004));
        Assert.DoesNotContain("[1,80801]", await ReadyAsync(11004, 80501));
        Assert.Contains("[1,80801]", await ReadyAsync(11004, 80501, 70108));

        async Task<string> ReadyAsync(params uint[] finished)
        {
            await OnPlayerAsync(player => {
                player.Tasks.Load([], finished.Select(id => (1u, id)));
                player.TaskAcceptanceData();
                Assert.Equal(finished.Contains(80501u), player.Tasks.PendingAcceptance.Any(task => task.TaskId == 80801));
            });
            return (await _http.GetFromJsonAsync<JsonElement>("missions")).GetProperty("ready").GetRawText();
        }
    }

    [Fact]
    public async Task MissionsShowTheHuntsOfTheBoard()
    {
        await EnterWorldAsync();
        await OnPlayerAsync(player => {
            player.HuntBoardData(1001);
            Assert.Equal(0, player.AcceptHunt(new CSHuntAcceptReq { HuntId = 101304, BoardId = 1001, AcceptType = EnmHuntAcceptType.Board }).Result);
            player.Hunts.Complete(player.Hunts.Entry(101304)!);
            Assert.Equal(0, player.AcceptHunt(new CSHuntAcceptReq { HuntId = 101302, BoardId = 1001, AcceptType = EnmHuntAcceptType.Board }).Result);
        });

        var missions = await _http.GetFromJsonAsync<JsonElement>("missions");

        Assert.Contains("[3,101304]", missions.GetProperty("finished").GetRawText());
        Assert.Contains("[3,101202]", missions.GetProperty("ready").GetRawText());
        Assert.DoesNotContain("[3,101302]", missions.GetProperty("ready").GetRawText());
        var hunt = Assert.Single(missions.GetProperty("active").EnumerateArray(), row => row.GetProperty("type").GetInt32() == 3);
        Assert.Equal((101302, 0, 2), (hunt.GetProperty("id").GetInt32(), hunt.GetProperty("step").GetInt32(), hunt.GetProperty("steps").GetInt32()));
    }

    [Fact]
    public async Task UnstuckTakesThePlayerToTheChosenPlaceOnce()
    {
        await EnterWorldAsync();
        const ulong target = 100001001002;
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync("travel", new { map = "100001001002", x = 1 })).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync("travel", new { map = "1", x = 1, y = 1, z = 1 })).Status);
        var (status, body) = await PostAsync("travel", new { map = $"{target}", x = 5000.4, y = 6000, z = 700 });
        Assert.Equal((HttpStatusCode.OK, 120), (status, body.GetProperty("seconds").GetInt32()));
        Pushed();

        var codec = new SessionCodec(_aes);
        var enter = new CSEnterMap { RoleId = 1, MapId = 100001001001, TeleportId = 77 };
        await SendAsync(codec, EClientServerCmds.CsEnterMap, enter);
        var ready = SCMapReadyNtf.Parser.ParseFrom(await AnswerAsync(EClientServerCmds.ScMapReadyNtf, out var before));
        var entered = SCEnterMap.Parser.ParseFrom(before.Single(packet => packet.Head.Cmd == (uint)EClientServerCmds.ScEnterMap).Body);

        Assert.Equal((0, target, 0ul), (entered.Result, entered.MapId, entered.TeleportId));
        Assert.Equal((target, 0ul, EnmBornPosType.EnmBornPosition), (ready.MapId, ready.TeleportId, ready.BornPosType));
        Assert.Equal((4880, 6000, 800), (ready.LastLogoutLocation.X, ready.LastLogoutLocation.Y, ready.LastLogoutLocation.Z));

        await SendAsync(codec, EClientServerCmds.CsFinEnterMap, new CSFinEnterMap { RoleId = 1, MapId = target });
        Assert.Equal(0, SCFinEnterMap.Parser.ParseFrom(await AnswerAsync(EClientServerCmds.ScFinEnterMap, out _)).Result);

        // The next Unstuck is the game's own again.
        await SendAsync(codec, EClientServerCmds.CsEnterMap, new CSEnterMap { RoleId = 1, MapId = 100001001001 });
        Assert.Equal(100001001001ul, SCMapReadyNtf.Parser.ParseFrom(await AnswerAsync(EClientServerCmds.ScMapReadyNtf, out _)).MapId);
    }

    private Task OnPlayerAsync(Action<Player> change) => Runtime.Sessions.FirstInGame()!.RequestAsync((ctx, _) => {
        change(ctx.Player);
        return Task.FromResult<object>(true);
    }, TimeSpan.FromSeconds(10));

    /// <summary>Waits for the packet and returns its body, with everything that came up to then.</summary>
    private Task<ByteString> AnswerAsync(EClientServerCmds command, out List<CSMsgPkg> received)
    {
        var all = received = [];
        return Wait();

        async Task<ByteString> Wait()
        {
            for (var attempt = 0; attempt < 200; attempt++)
            {
                all.AddRange(Pushed());
                if (all.FirstOrDefault(packet => packet.Head.Cmd == (uint)command) is { } found) return found.Body;
                await Task.Delay(50);
            }

            throw new TimeoutException($"no {command} arrived, only {string.Join(", ", all.Select(packet => (EClientServerCmds)packet.Head.Cmd))}");
        }
    }

    [Fact]
    public async Task ItemsAreCheckedBeforeAnythingIsGiven()
    {
        await EnterWorldAsync();
        var units = fixture.Data.Items;
        const uint equipment = 71201011;
        const uint autoBuff = 21207001;
        var expired = units.Get(21100012)!;
        var runCurrency = fixture.Data.Wanted.RunCurrencies.First();

        foreach (var bad in new object[] {
                     Item(1, 0), Item(1, -1), Item(1, units.HoldLimit(1) + 1L), Item(uint.MaxValue, 1), Item(equipment, 101),
                     Item(autoBuff, 2), Item(expired.Id, expired.HoldLimit), Item(runCurrency, 1), Item(60100008, 1)
                 })
        {
            var (status, body) = await PostAsync("items", new { items = new[] { Item(11201001, 1), bad } });
            Assert.True(status == HttpStatusCode.BadRequest, $"{bad} got {status}: {body}");
            Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("error").GetString()));
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync("items", new { items = Array.Empty<object>() })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync("items", new { items = Enumerable.Range(1, 101).Select(id => Item(id, 1)) })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync("items", new { items = new object?[] { null } })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync("items", new { items = new string('x', 70_000) })).Status);
        Assert.Empty(Pushed());

        var (ok, granted) = await PostAsync("items", new { items = new[] { Item(1, 100), Item(equipment, 2) } });
        Assert.Equal(HttpStatusCode.OK, ok);
        Assert.Equal([(1L, 100L), (equipment, 2L)], granted.GetProperty("granted").EnumerateArray()
            .Select(item => (item.GetProperty("id").GetInt64(), item.GetProperty("count").GetInt64())));
        Assert.Equal(0, granted.GetProperty("mailed").GetArrayLength());
        Assert.Contains(Pushed(), packet => packet.Head.Cmd == (uint)EClientServerCmds.ScMoneyUpdate);
    }

    [Fact]
    public async Task ItemsAboveTheHoldLimitAreMailed()
    {
        await EnterWorldAsync();
        const uint item = 11201001;
        var limit = fixture.Data.Items.HoldLimit(item);
        await PostAsync("items", new { items = new[] { Item(item, limit) } });

        var (_, body) = await PostAsync("items", new { items = new[] { Item(item, 3) } });

        Assert.Equal(0, body.GetProperty("granted").GetArrayLength());
        Assert.Equal(3, Assert.Single(body.GetProperty("mailed").EnumerateArray()).GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task ARequestIsAnsweredWhenTheSessionCloses()
    {
        await EnterWorldAsync();
        var handle = Runtime.Sessions.FirstInGame()!;
        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var running = handle.RequestAsync(async (_, _) => {
            started.SetResult();
            await release.Task;
            return "done";
        }, TimeSpan.FromSeconds(10));
        await started.Task;
        var queued = handle.RequestAsync((_, _) => Task.FromResult<object>("late"), TimeSpan.FromSeconds(10));

        await _stop.CancelAsync();
        release.SetResult();

        Assert.Equal("done", await running);
        // The loop may still run what it had already taken in. Either way the caller gets an answer.
        Assert.True(await queued is null or "late");
        Assert.Null(await handle.RequestAsync((_, _) => Task.FromResult<object>("never"), TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task ARequestThatTimedOutNeverRuns()
    {
        await EnterWorldAsync();
        var handle = Runtime.Sessions.FirstInGame()!;
        var release = new TaskCompletionSource();
        var ran = false;
        var blocking = handle.RequestAsync(async (_, _) => {
            await release.Task;
            return true;
        }, TimeSpan.FromSeconds(10));

        await Assert.ThrowsAsync<TimeoutException>(() => handle.RequestAsync((_, _) => {
            ran = true;
            return Task.FromResult<object>(true);
        }, TimeSpan.FromMilliseconds(100)));
        release.SetResult();
        await blocking;
        await handle.RequestAsync((_, _) => Task.FromResult<object>(true), TimeSpan.FromSeconds(10));

        Assert.False(ran);
    }

    private static object Item(long id, long count) => new { id, count };
}
