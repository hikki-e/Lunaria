using System.Threading.Channels;
using Lunaria.Game.Player;
using Microsoft.Extensions.Logging;

namespace Lunaria.GameServer.Net;

public sealed class PlayerHandle
{
    private readonly Channel<PlayerNotification> _channel;
    private readonly ILogger _logger;
    private readonly TaskCompletionSource _takenOver =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public PlayerHandle(Channel<PlayerNotification> channel, ILogger logger)
    {
        _channel = channel;
        _logger = logger;
    }

    public bool IsClosed => _channel.Reader.Completion.IsCompleted;
    public long RoleId { get; set; }

    public bool TryNotify(long role, Google.Protobuf.IMessage message)
    {
        if (_channel.Writer.TryWrite(new PlayerNotification.Message(role, message))) return true;

        _logger.LogWarning("Cannot queue {MessageType} for role {RoleId}; client must refresh persisted social data", message.GetType().Name,
            role);
        return false;
    }

    /// <summary>Runs work in the event loop of this session. Returns null if the session closed before it could run.</summary>
    /// <exception cref="TimeoutException">The session is busy. Work that has not started by then never runs.</exception>
    public async Task<object?> RequestAsync(Func<NetContext, Func<Player, Task>, Task<object>> run, TimeSpan timeout)
    {
        var request = new PlayerNotification.Request(run);
        using var expired = new CancellationTokenSource(timeout);

        try
        {
            await _channel.Writer.WriteAsync(request, expired.Token).ConfigureAwait(false);
            // The session acknowledges a takeover whenever it ends, after the last request has run.
            await Task.WhenAny(request.Answer.Task, _takenOver.Task).WaitAsync(expired.Token).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            request.Answer.TrySetCanceled(CancellationToken.None);
            throw new TimeoutException("the session did not answer in time");
        }

        return request.Answer.Task.IsCompleted ? await request.Answer.Task.ConfigureAwait(false) : null;
    }

    public async Task<bool> RequestTakeoverAsync()
    {
        try
        {
            await _channel.Writer.WriteAsync(PlayerNotification.TakeOver).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            return false;
        }

        await _takenOver.Task.ConfigureAwait(false);
        return true;
    }

    public void AcknowledgeTakeover() => _takenOver.TrySetResult();
}
