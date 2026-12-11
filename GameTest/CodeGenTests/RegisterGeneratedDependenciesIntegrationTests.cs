using System.Reflection;
using App;
using App.Scopes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Moq;

namespace SpaceBattle.Lib.Test;

public class RegisterGeneratedDependenciesIntegrationTests : IDisposable
{
    public RegisterGeneratedDependenciesIntegrationTests()
    {
        new InitCommand().Execute();
        var scope = Ioc.Resolve<object>("IoC.Scope.Create");
        Ioc.Resolve<App.ICommand>("IoC.Scope.Current.Set", scope).Execute();
    }

    public void Dispose()
    {
        Ioc.Resolve<App.ICommand>("IoC.Scope.Current.Clear").Execute();
    }

    private static RegisterGeneratedDependenciesCommand CreateCommand(Assembly targetAssembly)
    {
        var naming = new NamingConventions();
        var templatesDir = Path.Combine(AppContext.BaseDirectory, "CodeGen", "Templates");
        return new RegisterGeneratedDependenciesCommand(
            targetAssembly,
            new MetadataScanner(),
            new AdapterCodeBuilder(
                naming,
                ScribanTemplateRenderer.FromFile(Path.Combine(templatesDir, "AdapterTemplate.txt"))),
            new RegistrationCodeBuilder(
                [new AdapterParameterRule(naming), new DirectCastParameterRule()],
                naming,
                ScribanTemplateRenderer.FromFile(Path.Combine(templatesDir, "RegistrationTemplate.txt"))),
            new RuntimeCompiler());
    }

    [Fact]
    public void EndToEnd_ScansRealGameAssembly_CompilesAndExecutesMoveCommand()
    {
        var position = new Vector(10, 20);
        var speed = new Vector(3, -5);

        var uObj = new Mock<IUObject>();
        uObj.Setup(o => o.getProperty("Pos")).Returns(() => position);
        uObj.Setup(o => o.getProperty("Speed")).Returns(() => speed);
        uObj.Setup(o => o.setProperty("Pos", It.IsAny<object>()))
            .Callback<string, object>((_, v) => position = (Vector)v);

        Ioc.Resolve<App.ICommand>(
            "IoC.Register",
            "Properties.Pos",
            (object[] args) => ((IUObject)args[0]).getProperty("Pos")).Execute();

        Ioc.Resolve<App.ICommand>(
            "IoC.Register",
            "Properties.Pos.Set",
            (object[] args) => new GameUObjectSetPropertyCommand((IUObject)args[0], "Pos", args[1])).Execute();

        Ioc.Resolve<App.ICommand>(
            "IoC.Register",
            "Properties.Speed",
            (object[] args) => ((IUObject)args[0]).getProperty("Speed")).Execute();

        CreateCommand(typeof(MoveCommand).Assembly).Execute();

        var moveCommand = Ioc.Resolve<App.ICommand>(
            new NamingConventions().GetCommandIoCKey(typeof(MoveCommand)),
            uObj.Object);

        moveCommand.Execute();

        Assert.Equal(new Vector(13, 15), position);
    }

    [Fact]
    public void EndToEnd_MultiParamMixedCommand_CompilesAndExecutes()
    {
        const string sampleSource = @"
using SpaceBattle.Lib;

namespace DynamicSample
{
    public interface IAcceleratable
    {
        int Velocity { get; set; }
    }

    public class AccelerateCommand : ICommand
    {
        private readonly IAcceleratable _target;
        private readonly int _delta;

        public AccelerateCommand(IAcceleratable target, int delta)
        {
            _target = target;
            _delta = delta;
        }

        public void Execute()
        {
            _target.Velocity += _delta;
        }
    }
}";

        var tempDllPath = Path.Combine(Path.GetTempPath(), $"DynamicSample_{Guid.NewGuid():N}.dll");
        try
        {
            var refs = AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && !string.IsNullOrWhiteSpace(a.Location))
                .Select(a => MetadataReference.CreateFromFile(a.Location))
                .ToList();

            var compilation = CSharpCompilation.Create(
                Path.GetFileNameWithoutExtension(tempDllPath),
                [CSharpSyntaxTree.ParseText(sampleSource)],
                refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            var emitResult = compilation.Emit(tempDllPath);
            Assert.True(emitResult.Success, string.Join(Environment.NewLine, emitResult.Diagnostics));

            var sampleAssembly = Assembly.LoadFrom(tempDllPath);

            int velocity = 5;
            var uObj = new Mock<IUObject>();
            uObj.Setup(o => o.getProperty("Velocity")).Returns(() => velocity);
            uObj.Setup(o => o.setProperty("Velocity", It.IsAny<object>()))
                .Callback<string, object>((_, v) => velocity = (int)v);

            Ioc.Resolve<App.ICommand>(
                "IoC.Register",
                "Properties.Velocity",
                (object[] args) => ((IUObject)args[0]).getProperty("Velocity")).Execute();

            Ioc.Resolve<App.ICommand>(
                "IoC.Register",
                "Properties.Velocity.Set",
                (object[] args) => new GameUObjectSetPropertyCommand((IUObject)args[0], "Velocity", args[1])).Execute();

            CreateCommand(sampleAssembly).Execute();

            var cmd = Ioc.Resolve<App.ICommand>("Commands.DynamicSample_AccelerateCommand", uObj.Object, 10);
            cmd.Execute();

            Assert.Equal(15, velocity);
        }
        finally
        {
            if (File.Exists(tempDllPath))
            {
                try { File.Delete(tempDllPath); } catch { /* locked by AppDomain */ }
            }
        }
    }

    [Fact]
    public void Execute_UsesInjectedAbstractions()
    {
        var adapterMeta = new AdapterInterfaceMetadata(typeof(IMovable), []);
        var commandMeta = new CommandMetadata(typeof(MoveCommand), []);
        var scanResult = new MetadataScanResult([commandMeta], [adapterMeta]);

        var scanner = new Mock<IMetadataScanner>();
        scanner.Setup(s => s.Scan(typeof(MoveCommand).Assembly)).Returns(scanResult);

        var adapterBuilder = new Mock<IAdapterCodeBuilder>();
        adapterBuilder.Setup(b => b.Build(adapterMeta)).Returns("// adapter");

        var registrationBuilder = new Mock<IRegistrationCodeBuilder>();
        registrationBuilder.Setup(b => b.Build(scanResult.Adapters, scanResult.Commands)).Returns(@"
namespace Generated
{
    public static class DependencyRegistrar
    {
        public static bool Called { get; private set; }
        public static void RegisterAll() => Called = true;
    }
}");

        var compiledAssembly = new RuntimeCompiler().Compile([
            @"
namespace Generated
{
    public static class DependencyRegistrar
    {
        public static bool Called { get; private set; }
        public static void RegisterAll() => Called = true;
    }
}"
        ]);

        var compiler = new Mock<IRuntimeCompiler>();
        compiler.Setup(c => c.Compile(
                It.Is<IReadOnlyList<string>>(s => s.Count == 2),
                null,
                It.IsAny<IEnumerable<Assembly>?>()))
            .Returns(compiledAssembly);

        var cmd = new RegisterGeneratedDependenciesCommand(
            typeof(MoveCommand).Assembly,
            scanner.Object,
            adapterBuilder.Object,
            registrationBuilder.Object,
            compiler.Object);

        cmd.Execute();

        var registrarType = compiledAssembly.GetType("Generated.DependencyRegistrar")!;
        Assert.True((bool)registrarType.GetProperty("Called")!.GetValue(null)!);
        scanner.VerifyAll();
        adapterBuilder.VerifyAll();
        registrationBuilder.VerifyAll();
        compiler.VerifyAll();
    }

    [Fact]
    public void RuntimeCompiler_InvalidCode_ThrowsRuntimeCompilationException()
    {
        var compiler = new RuntimeCompiler();
        var ex = Assert.Throws<RuntimeCompilationException>(() =>
            compiler.Compile(["public class Broken { invalid syntax }"]));

        Assert.NotEmpty(ex.Diagnostics);
        Assert.Single(ex.Sources);
    }

    [Fact]
    public void RuntimeCompiler_CachesCompiledAssembly_AndSkipsInMemoryAdditionalReferences()
    {
        var compiler = new RuntimeCompiler();
        var inMemoryAsm = compiler.Compile(["public class Helper { }"]);
        var sources = new[] { "public class CachedSample { }" };

        var first = compiler.Compile(sources, additionalAssemblies: [inMemoryAsm]);
        var second = compiler.Compile(sources);

        Assert.Same(first, second);
    }

    [Fact]
    public void Constructor_ThrowsArgumentNullException_WhenDependenciesAreNull()
    {
        var scanner = new Mock<IMetadataScanner>().Object;
        var adapterBuilder = new Mock<IAdapterCodeBuilder>().Object;
        var registrationBuilder = new Mock<IRegistrationCodeBuilder>().Object;
        var compiler = new Mock<IRuntimeCompiler>().Object;
        var asm = typeof(MoveCommand).Assembly;

        Assert.Throws<ArgumentNullException>(() =>
            new RegisterGeneratedDependenciesCommand(null!, scanner, adapterBuilder, registrationBuilder, compiler));
        Assert.Throws<ArgumentNullException>(() =>
            new RegisterGeneratedDependenciesCommand(asm, null!, adapterBuilder, registrationBuilder, compiler));
        Assert.Throws<ArgumentNullException>(() =>
            new RegisterGeneratedDependenciesCommand(asm, scanner, null!, registrationBuilder, compiler));
        Assert.Throws<ArgumentNullException>(() =>
            new RegisterGeneratedDependenciesCommand(asm, scanner, adapterBuilder, null!, compiler));
        Assert.Throws<ArgumentNullException>(() =>
            new RegisterGeneratedDependenciesCommand(asm, scanner, adapterBuilder, registrationBuilder, null!));
    }

    [Fact]
    public void Execute_ThrowsWhenRegistrarOrMethodMissing()
    {
        var scanner = new Mock<IMetadataScanner>();
        scanner.Setup(s => s.Scan(It.IsAny<Assembly>()))
            .Returns(new MetadataScanResult([], []));

        var adapterBuilder = new Mock<IAdapterCodeBuilder>();
        var registrationBuilder = new Mock<IRegistrationCodeBuilder>();
        registrationBuilder.Setup(b => b.Build(
                It.IsAny<IReadOnlyList<AdapterInterfaceMetadata>>(),
                It.IsAny<IReadOnlyList<CommandMetadata>>()))
            .Returns("// empty");

        var emptyAsm = new RuntimeCompiler().Compile(["public class Empty { }"]);
        var noMethodAsm = new RuntimeCompiler().Compile(["namespace Generated { public static class DependencyRegistrar { } }"]);

        var compiler = new Mock<IRuntimeCompiler>();
        compiler.SetupSequence(c => c.Compile(It.IsAny<IReadOnlyList<string>>(), null, It.IsAny<IEnumerable<Assembly>?>()))
            .Returns(emptyAsm)
            .Returns(noMethodAsm);

        var cmd = new RegisterGeneratedDependenciesCommand(
            typeof(MoveCommand).Assembly,
            scanner.Object,
            adapterBuilder.Object,
            registrationBuilder.Object,
            compiler.Object);

        Assert.Throws<InvalidOperationException>(() => cmd.Execute());
        Assert.Throws<InvalidOperationException>(() => cmd.Execute());
    }
}
