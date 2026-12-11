namespace SpaceBattle.Lib;

public sealed class AdapterParameterRule : IParameterResolutionRule
{
    private readonly INamingConventions _naming;

    public AdapterParameterRule(INamingConventions naming)
    {
        _naming = naming ?? throw new ArgumentNullException(nameof(naming));
    }

    public bool CanResolve(ParameterMetadata parameter)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        return parameter.IsAdapterInterface;
    }

    public string BuildArgumentExpression(ParameterMetadata parameter)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        var typeName = TypeNameFormatter.Format(parameter.ParameterType);
        var adapterKey = _naming.GetAdapterIoCKey(parameter.ParameterType);
        return $"Ioc.Resolve<{typeName}>(\"{adapterKey}\", args[{parameter.Index}])";
    }
}

public sealed class DirectCastParameterRule : IParameterResolutionRule
{
    public bool CanResolve(ParameterMetadata parameter)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        return !parameter.IsAdapterInterface;
    }

    public string BuildArgumentExpression(ParameterMetadata parameter)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        var typeName = TypeNameFormatter.Format(parameter.ParameterType);
        return $"({typeName})args[{parameter.Index}]";
    }
}
