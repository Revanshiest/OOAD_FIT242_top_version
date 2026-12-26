namespace SpaceBattle.Server;

internal interface IGameIntentHandler
{
    void Handle(GameContext game, CommandDescriptor descriptor);
}

/// <summary>
/// Dispatches a dequeued intent by its serialized command type. The default
/// handler executes gameplay commands; server-owned intents register their
/// handlers here instead of adding branches to the scheduler.
/// </summary>
internal sealed class GameIntentProcessor
{
    private readonly Dictionary<string, IGameIntentHandler> _handlers = new(StringComparer.Ordinal);
    private readonly IGameIntentHandler _commandHandler;

    public GameIntentProcessor(GameCommandExecutor executor)
    {
        _commandHandler = new ExecuteGameCommandIntentHandler(executor);
        _handlers.Add(CommandDescriptor.CancelScheduleCommandType, new CancelScheduleIntentHandler());
    }

    public void Process(GameContext game, CommandDescriptor descriptor)
    {
        if (descriptor.Schedule is not null)
        {
            game.Schedule.Register(descriptor, game.Tick);
            return;
        }

        if (_handlers.TryGetValue(descriptor.CommandType, out var handler))
        {
            handler.Handle(game, descriptor);
            return;
        }

        _commandHandler.Handle(game, descriptor);
    }

    private sealed class ExecuteGameCommandIntentHandler(GameCommandExecutor executor) : IGameIntentHandler
    {
        public void Handle(GameContext game, CommandDescriptor descriptor)
        {
            executor.Execute(game, descriptor);
        }
    }

    private sealed class CancelScheduleIntentHandler : IGameIntentHandler
    {
        public void Handle(GameContext game, CommandDescriptor descriptor)
        {
            if (!descriptor.Args.TryGetValue("cancelMessageId", out var raw) ||
                raw is not string cancelMessageId ||
                string.IsNullOrWhiteSpace(cancelMessageId))
            {
                throw new InvalidOperationException(
                    "Cancellation intent requires a non-empty cancelMessageId argument.");
            }

            if (!game.Schedule.Cancel(descriptor.SessionId, cancelMessageId))
            {
                throw new InvalidOperationException($"Scheduled message '{cancelMessageId}' was not found.");
            }
        }
    }
}
