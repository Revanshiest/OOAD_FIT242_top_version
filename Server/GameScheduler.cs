namespace SpaceBattle.Server;

public sealed record ExecutionFailure(string GameId, string MessageId, string Error);

/// <summary>
/// Round-robin scheduler over ready games. One pass gives each ready game up
/// to the configured quantum, activating its scope first, then captures at
/// most one new snapshot version for that game.
/// </summary>
public sealed class GameScheduler
{
    public const string MigrationCommandType = "__migration__";

    private readonly SessionService _sessions;
    private readonly GameCommandExecutor _executor;
    private readonly int _commandsPerGamePerPass;
    private readonly Action<object?> _activateScope;
    private readonly GamePlacementService? _placement;
    private readonly List<ExecutionFailure> _failures = [];

    public GameScheduler(
        SessionService sessions,
        GameCommandExecutor executor,
        int commandsPerGamePerPass,
        Action<object?> activateScope,
        GamePlacementService? placement = null)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(executor);
        ArgumentNullException.ThrowIfNull(activateScope);
        if (commandsPerGamePerPass <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(commandsPerGamePerPass));
        }

        _sessions = sessions;
        _executor = executor;
        _commandsPerGamePerPass = commandsPerGamePerPass;
        _activateScope = activateScope;
        _placement = placement;
    }

    public IReadOnlyList<ExecutionFailure> Failures => _failures;

    public int RunPass()
    {
        var attempted = 0;
        foreach (var game in _sessions.GetGames())
        {
            if (game.PendingCount == 0)
            {
                continue;
            }

            if (game.Scope is not null)
            {
                _activateScope(game.Scope);
            }

            for (var i = 0; i < _commandsPerGamePerPass; i++)
            {
                if (!game.TryDequeue(out var descriptor))
                {
                    break;
                }

                attempted++;
                try
                {
                    ProcessDescriptor(game, descriptor!);
                }
                catch (Exception ex)
                {
                    _failures.Add(new ExecutionFailure(game.GameId, descriptor!.MessageId, ex.Message));
                }
            }

            _sessions.CaptureGame(game);
        }

        return attempted;
    }

    private void ProcessDescriptor(GameContext game, CommandDescriptor descriptor)
    {
        if (descriptor.CommandType == MigrationCommandType)
        {
            CompleteMigration(game);
            return;
        }

        _executor.Execute(game, descriptor);
    }

    private void CompleteMigration(GameContext game)
    {
        if (_placement is null)
        {
            throw new InvalidOperationException("Migration marker without a placement service.");
        }

        _placement.CompleteMigration(game.GameId);
    }
}
