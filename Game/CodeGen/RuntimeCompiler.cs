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
/// Compiles generated C# source files into an in-memory <see cref="Assembly"/> using Roslyn.
/// </summary>
public sealed class RuntimeCompiler : IRuntimeCompiler
{
    public Assembly Compile(
        IReadOnlyList<string> sources,
        string? assemblyName = null,
        IEnumerable<Assembly>? additionalAssemblies = null)
    {
        ArgumentNullException.ThrowIfNull(sources);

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
                .Where(d => d.Severity == DiagnosticSeverity.Error || d.IsWarningAsError)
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
        var locations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var references = new List<MetadataReference>();

        void AddAssembly(Assembly asm)
        {
            if (asm.IsDynamic || string.IsNullOrWhiteSpace(asm.Location) || !File.Exists(asm.Location))
            {
                return;
            }

            if (locations.Add(asm.Location))
            {
                references.Add(MetadataReference.CreateFromFile(asm.Location));
            }
        }

        AddAssembly(typeof(object).Assembly);
        AddAssembly(typeof(App.Ioc).Assembly);
        AddAssembly(typeof(App.ICommand).Assembly);
        AddAssembly(typeof(IUObject).Assembly);

        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            AddAssembly(asm);
        }

        if (additionalAssemblies is not null)
        {
            foreach (var asm in additionalAssemblies)
            {
                AddAssembly(asm);
            }
        }

        return references;
    }
}
