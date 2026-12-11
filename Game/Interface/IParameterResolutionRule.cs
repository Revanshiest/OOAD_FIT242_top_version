namespace SpaceBattle.Lib;

/// <summary>
/// Strategy for generating a C# argument expression from a command constructor parameter.
/// </summary>
public interface IParameterResolutionRule
{
    bool CanResolve(ParameterMetadata parameter);
    string BuildArgumentExpression(ParameterMetadata parameter);
}
