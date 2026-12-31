using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lunaria.GameServer.Net;
using Lunaria.Game.Player;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lunaria.GameServer.Admin;

/// <summary>Local HTTP API the launcher uses to give items, collect chests and back up the save.</summary>
public sealed class AdminService(GameServerOptions options, GameServerRuntime runtime, ILogger<AdminService> logger) : BackgroundService
{
    private const string TokenHeader = "X-Admin-Token";
    private const int MaxBodyBytes = 64 * 1024;
    private const int ChestBatch = 20;
    private static readonly TimeSpan SessionTimeout = TimeSpan.FromSeconds(20);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.AdminPort <= 0 || string.IsNullOrEmpty(options.AdminToken))
            return;

        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{options.AdminPort}/");

        try
        {
            listener.Start();
        }
        catch (HttpListenerException ex)
        {
            logger.LogError("admin API could not listen on port {Port}: {Message}", options.AdminPort, ex.Message);
            return;
        }

        logger.LogInformation("admin API listening on 127.0.0.1:{Port}", options.AdminPort);
        await using var stop = stoppingToken.Register(listener.Stop);

        while (!stoppingToken.IsCancellationRequested)
        {
            HttpListenerContext http;

            try
            {
                http = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                if (stoppingToken.IsCancellationRequested) return;

                logger.LogWarning("admin API request lost: {Message}", ex.Message);
                continue;
            }

            _ = Task.Run(() => AnswerAsync(http), CancellationToken.None);
        }
    }

    private async Task AnswerAsync(HttpListenerContext http)
    {
        int status;
        object body;

        try
        {
            (status, body) = (200, await HandleAsync(http.Request).ConfigureAwait(false));
        }
        catch (AdminException ex)
        {
            (status, body) = (ex.Status, new { error = ex.Message });
        }
        catch (JsonException)
        {
            (status, body) = (400, new { error = "The request body is not the expected JSON." });
        }
        catch (TimeoutException)
        {
            (status, body) = (503, new { error = "The game session is busy and did not answer in time. The change may still be applied." });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "admin request {Method} {Path} failed", http.Request.HttpMethod, http.Request.Url?.AbsolutePath);
            (status, body) = (500, new { error = "The game server failed to handle the request. Its log has the details." });
        }

        try
        {
            http.Response.StatusCode = status;
            http.Response.ContentType = "application/json; charset=utf-8";
            http.Response.Close(JsonSerializer.SerializeToUtf8Bytes(body, Json), willBlock: false);
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
        {
            logger.LogDebug("admin client went away: {Message}", ex.Message);
        }
    }

    private async Task<object> HandleAsync(HttpListenerRequest request)
    {
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(request.Headers[TokenHeader] ?? ""), Encoding.UTF8.GetBytes(options.AdminToken)))
            throw new AdminException(401, "The admin token is missing or wrong.");

        switch (request.HttpMethod, request.Url!.AbsolutePath)
        {
            case ("GET", "/status"):
                return await AskSessionAsync((ctx, _) => Task.FromResult(AdminOperations.Status(ctx.Player))).ConfigureAwait(false)
                       ?? new { player = (object?)null };

            case ("GET", "/chests"):
                return await InWorldAsync(AdminOperations.ListChestsAsync).ConfigureAwait(false);

            case ("POST", "/items"):
                {
                    var body = await ReadAsync<GiveItemsRequest>(request).ConfigureAwait(false);
                    return await InWorldAsync((ctx, save) => AdminOperations.GiveItemsAsync(ctx, save, body.Items)).ConfigureAwait(false);
                }

            case ("POST", "/chests/collect"):
                {
                    var ids = AdminOperations.ParseChestIds((await ReadAsync<ChestsRequest>(request).ConfigureAwait(false)).Ids);
                    return await CollectInBatchesAsync(ids, AdminOperations.CollectChestsAsync).ConfigureAwait(false);
                }

            case ("GET", "/collectables"):
                return await InWorldAsync((ctx, _) => AdminOperations.ListCollectablesAsync(ctx.Player)).ConfigureAwait(false);

            case ("POST", "/collectables/collect"):
                {
                    var ids = AdminOperations.CheckCollectableIds((await ReadAsync<ChestsRequest>(request).ConfigureAwait(false)).Ids);
                    return await CollectInBatchesAsync(ids, AdminOperations.CollectCollectablesAsync).ConfigureAwait(false);
                }

            case ("GET", "/missions"):
                return await InWorldAsync((ctx, _) => Task.FromResult(AdminOperations.Missions(ctx.Player, ctx.Assets))).ConfigureAwait(false);

            case ("POST", "/travel"):
                {
                    var body = await ReadAsync<TravelRequest>(request).ConfigureAwait(false);
                    return await InWorldAsync((ctx, _) => Task.FromResult(AdminOperations.Travel(ctx.Player, body))).ConfigureAwait(false);
                }

            case ("POST", "/chests/reset"):
                {
                    var ids = AdminOperations.ParseChestIds((await ReadAsync<ChestsRequest>(request).ConfigureAwait(false)).Ids);
                    return await InWorldAsync((ctx, save) => AdminOperations.ResetChestsAsync(ctx, save, ids)).ConfigureAwait(false);
                }

            case ("POST", "/backup"):
                return await BackUpAsync((await ReadAsync<BackupRequest>(request).ConfigureAwait(false)).Path).ConfigureAwait(false);

            default:
                throw new AdminException(404, "There is no such admin request.");
        }
    }

    private async Task<object?> AskSessionAsync(Func<NetContext, Func<Player, Task>, Task<object>> run) =>
        runtime.Sessions.FirstInGame() is { } session
            ? await session.RequestAsync(run, SessionTimeout).ConfigureAwait(false)
            : null;

    private async Task<object> InWorldAsync(Func<NetContext, Func<Player, Task>, Task<object>> run) =>
        await AskSessionAsync((ctx, save) => AdminOperations.IsInWorld(ctx.Player)
            ? run(ctx, save)
            : throw new AdminException(409, "The player is still loading into the world.")).ConfigureAwait(false)
        ?? throw new AdminException(409, "Nobody is online in the world.");

    /// <summary>Each object takes a while to settle, so the session gets small batches and serves the client in between.</summary>
    private async Task<object> CollectInBatchesAsync<TId>(
        IReadOnlyList<TId> ids, Func<NetContext, Func<Player, Task>, IReadOnlyList<TId>, Task<object>> collect)
    {
        var done = new List<RemoteCollection<TId>>();

        foreach (var batch in ids.Distinct().Chunk(ChestBatch))
        {
            try
            {
                done.Add((RemoteCollection<TId>)await InWorldAsync((ctx, save) => collect(ctx, save, batch))
                    .ConfigureAwait(false));
            }
            catch (Exception ex) when (done.Count > 0)
            {
                // Earlier batches are saved, so the answer must still report them.
                logger.LogWarning(ex, "collection stopped early");
                var handled = done.SelectMany(part => part.Collected.Concat(part.Skipped.Select(skip => skip.Id))).ToHashSet();
                done.Add(new RemoteCollection<TId>([], ids.Distinct().Where(id => !handled.Contains(id))
                    .Select(id => (id, "The game session stopped answering. Reload the list to see their state.")).ToArray(), []));
                break;
            }
        }

        return AdminOperations.Describe(done);
    }

    private static async Task<T> ReadAsync<T>(HttpListenerRequest request)
    {
        var buffer = new byte[MaxBodyBytes + 1];
        var length = await request.InputStream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false).ConfigureAwait(false);

        if (length > MaxBodyBytes)
            throw new AdminException(400, "The request body is too large.");

        return JsonSerializer.Deserialize<T>(buffer.AsSpan(0, length), Json) ?? throw new JsonException();
    }

    private async Task<object> BackUpAsync(string? path)
    {
        if (path is null || !Path.IsPathFullyQualified(path) || !Directory.Exists(Path.GetDirectoryName(path)))
            throw new AdminException(400, "The backup path must be a full path in an existing folder.");

        try
        {
            // Claims the name, so that a second request cannot touch this backup. SQLite accepts an empty target.
            await using var claimed = new FileStream(path, FileMode.CreateNew);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new AdminException(400, Path.Exists(path) ? "The backup file already exists." : "The backup file cannot be created there.");
        }

        await using var db = await runtime.Db.CreateDbContextAsync().ConfigureAwait(false);

        try
        {
            await db.Database.ExecuteSqlAsync($"VACUUM INTO {path}").ConfigureAwait(false);
        }
        catch
        {
            // SQLite leaves an incomplete copy behind, which must not pass for a backup.
            File.Delete(path);
            throw;
        }

        return new { bytes = new FileInfo(path).Length };
    }
}

/// <summary>A refusal whose message is meant for the person using the launcher.</summary>
public sealed class AdminException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

public sealed record ItemRequest(uint Id, uint Count);

public sealed record GiveItemsRequest(IReadOnlyList<ItemRequest?>? Items);

public sealed record ChestsRequest(IReadOnlyList<string?>? Ids);

public sealed record TravelRequest(string? Map, double? X, double? Y, double? Z);

public sealed record BackupRequest(string? Path);
