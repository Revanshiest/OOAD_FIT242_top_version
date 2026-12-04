using System.Reflection;

namespace SpaceBattle.Lib;

/// <summary>
/// Orchestrates metadata scanning, source code generation, Roslyn compilation,
/// and IoC registration for all adapters and commands in a target assembly.
/// </summary>
public sealed class RegisterGeneratedDependenciesCommand : ICommand
{
    private readonly Assembly _targetAssembly;
    private readonly IMetadataScanner _scanner;
    private readonly IAdapterCodeBuilder _adapterBuilder;
    private readonly IRegistrationCodeBuilder _registrationBuilder;
    private readonly IRuntimeCompiler _compiler;

    public RegisterGeneratedDependenciesCommand(
        Assembly targetAssembly,
        IMetadataScanner scanner,
        IAdapterCodeBuilder adapterBuilder,
        IRegistrationCodeBuilder registrationBuilder,
        IRuntimeCompiler compiler)
    {
        _targetAssembly = targetAssembly ?? throw new ArgumentNullException(nameof(targetAssembly));
        _scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
        _adapterBuilder = adapterBuilder ?? throw new ArgumentNullException(nameof(adapterBuilder));
        _registrationBuilder = registrationBuilder ?? throw new ArgumentNullException(nameof(registrationBuilder));
        _compiler = compiler ?? throw new ArgumentNullException(nameof(compiler));
    }

    public void Execute()
    {
        var scanResult = _scanner.Scan(_targetAssembly);

        var sources = new List<string>(scanResult.Adapters.Count + 1);
        foreach (var adapter in scanResult.Adapters)
        {
            sources.Add(_adapterBuilder.Build(adapter));
        }

        sources.Add(_registrationBuilder.Build(scanResult.Adapters, scanResult.Commands));

        var compiledAssembly = _compiler.Compile(
            sources,
            additionalAssemblies: [_targetAssembly]);

        var registrarType = compiledAssembly.GetType("Generated.DependencyRegistrar")
            ?? throw new InvalidOperationException("Compiled assembly does not contain 'Generated.DependencyRegistrar'.");

        var registerMethod = registrarType.GetMethod("RegisterAll", BindingFlags.Public | BindingFlags.Static)
            ?? throw new InvalidOperationException("'Generated.DependencyRegistrar' does not contain public static 'RegisterAll()' method.");

        registerMethod.Invoke(null, null);
    }
}
