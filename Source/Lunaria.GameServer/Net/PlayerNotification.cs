using Lunaria.Game.Player;

namespace Lunaria.GameServer.Net;

public abstract record PlayerNotification
{
    public static PlayerNotification TakeOver { get; } = new TakeOverRequest();
    private sealed record TakeOverRequest : PlayerNotification;
    public sealed record Message(long RoleId, Google.Protobuf.IMessage Body) : PlayerNotification;

    /// <summary>Work from outside the session. It runs in the event loop, with the save function for committed operations.</summary>
    public sealed record Request(Func<NetContext, Func<Player, Task>, Task<object>> Run) : PlayerNotification
    {
        public TaskCompletionSource<object> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
