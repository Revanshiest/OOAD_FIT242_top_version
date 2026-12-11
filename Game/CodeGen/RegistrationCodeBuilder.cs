namespace SpaceBattle.Lib;

/// <summary>
/// Generates the static <c>Generated.DependencyRegistrar</c> class that registers all adapters,
/// adapter factories and command factories into IoC without reflection using a Scriban <c>.txt</c> template.
/// </summary>
public sealed class RegistrationCodeBuilder : IRegistrationCodeBuilder
{
    private readonly IReadOnlyList<IParameterResolutionRule> _rules;
    private readonly INamingConventions _naming;
    private readonly ITemplateRenderer _renderer;

    public RegistrationCodeBuilder(
        IReadOnlyList<IParameterResolutionRule> rules,
        INamingConventions naming,
        ITemplateRenderer renderer)
    {
        _rules = rules ?? throw new ArgumentNullException(nameof(rules));
        _naming = naming ?? throw new ArgumentNullException(nameof(naming));
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
    }

    public string Build(
        IReadOnlyList<AdapterInterfaceMetadata> adapters,
        IReadOnlyList<CommandMetadata> commands)
    {
        ArgumentNullException.ThrowIfNull(adapters);
        ArgumentNullException.ThrowIfNull(commands);

        var adapterModels = new List<AdapterRegistrationModel>(adapters.Count);
        foreach (var adapter in adapters)
        {
            adapterModels.Add(new AdapterRegistrationModel(
                Key: _naming.GetAdapterIoCKey(adapter.InterfaceType),
                FactoryKey: _naming.GetAdapterFactoryIoCKey(adapter.InterfaceType),
                FactoryName: _naming.GetAdapterFactoryName(adapter.InterfaceType),
                InterfaceFullName: TypeNameFormatter.Format(adapter.InterfaceType)));
        }

        var commandModels = new List<CommandRegistrationModel>(commands.Count);
        foreach (var command in commands)
        {
            var paramExpressions = new List<string>(command.ConstructorParameters.Count);
            foreach (var parameter in command.ConstructorParameters)
            {
                paramExpressions.Add(ResolveParameterExpression(parameter));
            }

            commandModels.Add(new CommandRegistrationModel(
                Key: _naming.GetCommandIoCKey(command.CommandType),
                FullName: TypeNameFormatter.Format(command.CommandType),
                Parameters: paramExpressions));
        }

        var model = new RegistrationTemplateModel(
            UObjectFullName: TypeNameFormatter.Format(typeof(IUObject)),
            Adapters: adapterModels,
            Commands: commandModels);

        return _renderer.Render(model);
    }

    private string ResolveParameterExpression(ParameterMetadata parameter)
    {
        foreach (var rule in _rules)
        {
            if (rule.CanResolve(parameter))
            {
                return rule.BuildArgumentExpression(parameter);
            }
        }

        throw new InvalidOperationException(
            $"No parameter resolution rule matched parameter '{parameter.Index}' of type '{parameter.ParameterType.FullName}'.");
    }

    private sealed record RegistrationTemplateModel(
        string UObjectFullName,
        IReadOnlyList<AdapterRegistrationModel> Adapters,
        IReadOnlyList<CommandRegistrationModel> Commands);

    private sealed record AdapterRegistrationModel(
        string Key,
        string FactoryKey,
        string FactoryName,
        string InterfaceFullName);

    private sealed record CommandRegistrationModel(
        string Key,
        string FullName,
        IReadOnlyList<string> Parameters);
}
