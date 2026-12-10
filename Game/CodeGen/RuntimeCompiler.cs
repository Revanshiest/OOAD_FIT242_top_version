using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace SpaceBattle.Lib;

public sealed class RuntimeCompilationException : Exception
{
    public IReadOnlyList<Diagnostic> Diagnostics { get; }
    public IReadOnlyList<string> Sources { get; }

    public RuntimeCompilationException(
        string message,
        IReadOnlyList<Diagnostic> diagnostics,
        IReadOnlyList<string> sources)
        : base(message)
    {
        Diagnostics = diagnostics;
        Sources = sources;
    }
}

/// <summary>
/// Compiles generated C# source files into an in-memory <see cref="Assembly"/> using Roslyn,
/// caching compiled assemblies by source content and resolving references via
/// <c>TRUSTED_PLATFORM_ASSEMBLIES</c> and explicit assemblies.
/// </summary>
public sealed class RuntimeCompiler : IRuntimeCompiler
{
    private readonly ConcurrentDictionary<string, Assembly> _cache = new(StringComparer.Ordinal);

    public Assembly Compile(
        IReadOnlyList<string> sources,
        string? assemblyName = null,
        IEnumerable<Assembly>? additionalAssemblies = null)
    {
        ArgumentNullException.ThrowIfNull(sources);

        var cacheKey = $"{assemblyName ?? string.Empty}\0{string.Join("\0", sources)}";
        return _cache.GetOrAdd(cacheKey, _ => CompileCore(sources, assemblyName, additionalAssemblies));
    }

    private static Assembly CompileCore(
        IReadOnlyList<string> sources,
        string? assemblyName,
        IEnumerable<Assembly>? additionalAssemblies)
    {
        var syntaxTrees = sources
            .Select((src, idx) => CSharpSyntaxTree.ParseText(
                src,
                CSharpParseOptions.Default,
                path: $"Generated_{idx}.cs",
                encoding: Encoding.UTF8))
            .ToArray();

        var references = CollectMetadataReferences(additionalAssemblies);

        var compilation = CSharpCompilation.Create(
            assemblyName ?? $"GeneratedAdapters_{Guid.NewGuid():N}",
            syntaxTrees,
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        using var peStream = new MemoryStream();
        var emitResult = compilation.Emit(peStream);

        if (!emitResult.Success)
        {
            var errors = emitResult.Diagnostics
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .ToList();

            var messageBuilder = new StringBuilder();
            messageBuilder.AppendLine("Roslyn compilation failed with errors:");
            foreach (var diag in errors)
            {
                messageBuilder.AppendLine($"  {diag}");
            }
            messageBuilder.AppendLine();
            messageBuilder.AppendLine("Generated sources:");
            for (int i = 0; i < sources.Count; i++)
            {
                messageBuilder.AppendLine($"--- Source [{i}] ---");
                messageBuilder.AppendLine(sources[i]);
            }

            throw new RuntimeCompilationException(messageBuilder.ToString(), errors, sources);
        }

        peStream.Seek(0, SeekOrigin.Begin);
        return Assembly.Load(peStream.ToArray());
    }

    private static List<MetadataReference> CollectMetadataReferences(IEnumerable<Assembly>? additionalAssemblies)
    {
        var candidatePaths = new List<string>();

        void AddAssembly(Assembly asm)
        {
            if (!string.IsNullOrWhiteSpace(asm.Location))
            {
                candidatePaths.Add(asm.Location);
            }
        }

        AddAssembly(typeof(object).Assembly);
        AddAssembly(typeof(App.Ioc).Assembly);
        AddAssembly(typeof(App.ICommand).Assembly);
        AddAssembly(typeof(IUObject).Assembly);

        if (additionalAssemblies is not null)
        {
            foreach (var asm in additionalAssemblies)
            {
                AddAssembly(asm);
            }
        }

        var trusted = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        candidatePaths.AddRange(trusted);

        return candidatePaths
            .Where(File.Exists)
            .GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .Select(g => (MetadataReference)MetadataReference.CreateFromFile(g.First()))
            .ToList();
    }
}
