using System.Reflection;

namespace SpaceBattle.Lib;

public interface IRuntimeCompiler
{
    Assembly Compile(
        IReadOnlyList<string> sources,
        string? assemblyName = null,
        IEnumerable<Assembly>? additionalAssemblies = null);
}
