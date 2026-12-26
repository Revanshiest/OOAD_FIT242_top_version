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
    private readonly GameIntentProcessor _intentProcessor;
    private readonly int _commandsPerGamePerPass;
    private readonly Action<object?> _activateScope;
    private readonly GamePlacementService? _placement;
    private readonly ICommandErrorSink _errorSink;
    private readonly Action? _onCommandFinished;
    private readonly Func<object?>? _getCurrentScope;
    private readonly Func<CommandDescriptor, bool>? _onMigration;

    public GameScheduler(
        SessionService sessions,
        GameCommandExecutor executor,
        int commandsPerGamePerPass,
        Action<object?> activateScope,
        GamePlacementService? placement = null,
        ICommandErrorSink? errorSink = null,
        Action? onCommandFinished = null,
        Func<object?>? getCurrentScope = null,
        Func<CommandDescriptor, bool>? onMigration = null)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(executor);
        ArgumentNullException.ThrowIfNull(activateScope);
        if (commandsPerGamePerPass <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(commandsPerGamePerPass));
        }

        _sessions = sessions;
        _intentProcessor = new GameIntentProcessor(executor);
        _commandsPerGamePerPass = commandsPerGamePerPass;
        _activateScope = activateScope;
        _placement = placement;
        _errorSink = errorSink ?? new BoundedCommandErrorLog();
        _onCommandFinished = onCommandFinished;
        _getCurrentScope = getCurrentScope;
        _onMigration = onMigration;
    }

    public IReadOnlyList<ExecutionFailure> Failures => _errorSink.Failures;

    public int RunPass()
    {
        return RunPass(_sessions.GetGames());
    }

    public int RunPass(IReadOnlyList<GameContext> games)
    {
        ArgumentNullException.ThrowIfNull(games);
        var attempted = 0;
        foreach (var game in games)
        {
            if (game.PendingCount == 0 && game.Schedule.Count == 0)
            {
                continue;
            }

            object? previousScope = null;
            var switchedScope = false;
            if (game.Scope is not null)
            {
                if (_getCurrentScope is not null)
                {
                    previousScope = _getCurrentScope();
                    switchedScope = true;
                }

                _activateScope(game.Scope);
            }

            try
            {
                var tick = game.AdvanceTick();
                foreach (var dueCommand in game.Schedule.PromoteDue(tick))
                {
                    game.Enqueue(dueCommand);
                }

                var detached = false;
                for (var i = 0; i < _commandsPerGamePerPass; i++)
                {
                    if (!game.TryDequeue(out var descriptor))
                    {
                        break;
                    }

                    attempted++;
                    if (descriptor!.CommandType == MigrationCommandType && _onMigration is not null)
                    {
                        try
                        {
                            _onMigration(descriptor);
                        }
                        catch (Exception ex)
                        {
                            _errorSink.Record(new ExecutionFailure(game.GameId, descriptor.MessageId, ex.Message));
                        }
                        finally
                        {
                            _onCommandFinished?.Invoke();
                        }

                        detached = true;
                        break;
                    }

                    try
                    {
                        ProcessDescriptor(game, descriptor);
                    }
                    catch (Exception ex)
                    {
                        _errorSink.Record(new ExecutionFailure(game.GameId, descriptor.MessageId, ex.Message));
                    }
                    finally
                    {
                        _onCommandFinished?.Invoke();
                    }
                }

                if (!detached)
                {
                    _sessions.CaptureGame(game);
                }
            }
            finally
            {
                if (switchedScope)
                {
                    _activateScope(previousScope);
                }
            }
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

        _intentProcessor.Process(game, descriptor);
    }

    // Migration marker without an injected handler keeps the legacy in-place completion path.

    private void CompleteMigration(GameContext game)
    {
        if (_placement is null)
        {
            throw new InvalidOperationException("Migration marker without a placement service.");
        }

        _placement.CompleteMigration(game.GameId);
    }
}
