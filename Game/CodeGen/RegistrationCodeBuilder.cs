using System.Text;

namespace SpaceBattle.Lib;

/// <summary>
/// Generates the static <c>Generated.DependencyRegistrar</c> class that registers all adapters
/// and command factories into IoC without reflection.
/// </summary>
public sealed class RegistrationCodeBuilder : IRegistrationCodeBuilder
{
    private readonly IReadOnlyList<IParameterResolutionRule> _rules;
    private readonly INamingConventions _naming;

    public RegistrationCodeBuilder(
        IReadOnlyList<IParameterResolutionRule> rules,
        INamingConventions naming)
    {
        _rules = rules ?? throw new ArgumentNullException(nameof(rules));
        _naming = naming ?? throw new ArgumentNullException(nameof(naming));
    }

    public string Build(
        IReadOnlyList<AdapterInterfaceMetadata> adapters,
        IReadOnlyList<CommandMetadata> commands)
    {
        ArgumentNullException.ThrowIfNull(adapters);
        ArgumentNullException.ThrowIfNull(commands);

        var uObjectFullName = TypeNameFormatter.Format(typeof(IUObject));

        var sb = new StringBuilder();
        sb.AppendLine("using System;");
        sb.AppendLine("using App;");
        sb.AppendLine();
        sb.AppendLine("namespace Generated");
        sb.AppendLine("{");
        sb.AppendLine("    public static class DependencyRegistrar");
        sb.AppendLine("    {");
        sb.AppendLine("        public static void RegisterAll()");
        sb.AppendLine("        {");

        foreach (var adapter in adapters)
        {
            var adapterKey = _naming.GetAdapterIoCKey(adapter.InterfaceType);
            var adapterName = _naming.GetAdapterName(adapter.InterfaceType);

            sb.AppendLine("            Ioc.Resolve<App.ICommand>(");
            sb.AppendLine("                \"IoC.Register\",");
            sb.AppendLine($"                \"{adapterKey}\",");
            sb.AppendLine($"                (object[] args) => new Generated.{adapterName}(({uObjectFullName})args[0])");
            sb.AppendLine("            ).Execute();");
            sb.AppendLine();
        }

        foreach (var command in commands)
        {
            var commandKey = _naming.GetCommandIoCKey(command.CommandType);
            var commandFullName = TypeNameFormatter.Format(command.CommandType);

            sb.AppendLine("            Ioc.Resolve<App.ICommand>(");
            sb.AppendLine("                \"IoC.Register\",");
            sb.AppendLine($"                \"{commandKey}\",");

            if (command.ConstructorParameters.Count == 0)
            {
                sb.AppendLine($"                (object[] args) => new {commandFullName}()");
            }
            else
            {
                sb.AppendLine($"                (object[] args) => new {commandFullName}(");
                for (int i = 0; i < command.ConstructorParameters.Count; i++)
                {
                    var paramExpr = ResolveParameterExpression(command.ConstructorParameters[i]);
                    var suffix = i < command.ConstructorParameters.Count - 1 ? "," : string.Empty;
                    sb.AppendLine($"                    {paramExpr}{suffix}");
                }
                sb.AppendLine("                )");
            }

            sb.AppendLine("            ).Execute();");
            sb.AppendLine();
        }

        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("}");

        return sb.ToString();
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
}
