namespace SpaceBattle.Lib.Test;

public class CodeBuildersTests
{
    private static readonly string AdapterTemplatePath =
        Path.Combine(AppContext.BaseDirectory, "CodeGen", "Templates", "AdapterTemplate.txt");

    private static readonly string RegistrationTemplatePath =
        Path.Combine(AppContext.BaseDirectory, "CodeGen", "Templates", "RegistrationTemplate.txt");

    public interface ITestActor
    {
        int Score { get; set; }
        string Title { get; }
    }

    public class TestActorCommand : ICommand
    {
        public TestActorCommand(ITestActor actor, int delta) { }
        public void Execute() { }
    }

    public class TestNoArgCommand : ICommand
    {
        public void Execute() { }
    }

    [Fact]
    public void AdapterCodeBuilder_GeneratesExpectedClass()
    {
        var metadata = new AdapterInterfaceMetadata(
            typeof(ITestActor),
            [
                new PropertyMetadata("Score", typeof(int), true, true),
                new PropertyMetadata("Title", typeof(string), true, false),
                new PropertyMetadata("Hidden", typeof(int), false, false)
            ]);

        var naming = new NamingConventions();
        var code = new AdapterCodeBuilder(naming, ScribanTemplateRenderer.FromFile(AdapterTemplatePath)).Build(metadata);

        var expectedAdapterName = naming.GetAdapterName(typeof(ITestActor));
        var expectedInterface = TypeNameFormatter.Format(typeof(ITestActor));
        var expectedFactoryName = naming.GetAdapterFactoryName(typeof(ITestActor));

        Assert.Contains($"public class {expectedAdapterName} : {expectedInterface}", code);
        Assert.Contains($"public sealed class {expectedFactoryName} : IAdapterFactory<{expectedInterface}>", code);
        Assert.Contains($"public {expectedInterface} Create(SpaceBattle.Lib.IUObject obj)", code);
        Assert.Contains($"return new {expectedAdapterName}(obj);", code);
        Assert.Contains("get => Ioc.Resolve<System.Int32>(\"Properties.Score\", _item);", code);
        Assert.Contains("set => Ioc.Resolve<App.ICommand>(\"Properties.Score.Set\", _item, value).Execute();", code);
        Assert.Contains("get => Ioc.Resolve<System.String>(\"Properties.Title\", _item);", code);
        Assert.DoesNotContain("Properties.Title.Set", code);
        Assert.DoesNotContain("Hidden", code);
    }

    [Fact]
    public void RegistrationCodeBuilder_GeneratesExpectedRegistrar()
    {
        var adapter = new AdapterInterfaceMetadata(typeof(ITestActor), []);
        var mixedCmd = new CommandMetadata(
            typeof(TestActorCommand),
            [
                new ParameterMetadata(0, typeof(ITestActor), true),
                new ParameterMetadata(1, typeof(int), false)
            ]);
        var noArgCmd = new CommandMetadata(typeof(TestNoArgCommand), []);

        var naming = new NamingConventions();
        var code = new RegistrationCodeBuilder(
            [new AdapterParameterRule(naming), new DirectCastParameterRule()],
            naming,
            ScribanTemplateRenderer.FromFile(RegistrationTemplatePath)).Build([adapter], [mixedCmd, noArgCmd]);

        Assert.Contains("public static class DependencyRegistrar", code);
        Assert.Contains($"\"{naming.GetAdapterIoCKey(typeof(ITestActor))}\"", code);
        Assert.Contains($"\"{naming.GetAdapterFactoryIoCKey(typeof(ITestActor))}\"", code);
        Assert.Contains($"Ioc.Resolve<IAdapterFactory<{TypeNameFormatter.Format(typeof(ITestActor))}>>(\"{naming.GetAdapterFactoryIoCKey(typeof(ITestActor))}\").Create((SpaceBattle.Lib.IUObject)args[0])", code);
        Assert.DoesNotContain($"new Generated.{naming.GetAdapterName(typeof(ITestActor))}((", code);
        Assert.Contains($"\"{naming.GetCommandIoCKey(typeof(TestActorCommand))}\"", code);
        Assert.Contains($"Ioc.Resolve<{TypeNameFormatter.Format(typeof(ITestActor))}>(\"{naming.GetAdapterIoCKey(typeof(ITestActor))}\", args[0])", code);
        Assert.Contains("(System.Int32)args[1]", code);
        Assert.Contains($"(object[] args) => new {TypeNameFormatter.Format(typeof(TestNoArgCommand))}()", code);
    }

    [Fact]
    public void RegistrationCodeBuilder_ThrowsWhenNoRuleMatches()
    {
        var naming = new NamingConventions();
        var builder = new RegistrationCodeBuilder([], naming, ScribanTemplateRenderer.FromFile(RegistrationTemplatePath));
        var cmd = new CommandMetadata(
            typeof(TestActorCommand),
            [new ParameterMetadata(0, typeof(ITestActor), true)]);

        Assert.Throws<InvalidOperationException>(() => builder.Build([], [cmd]));
    }

    [Fact]
    public void BuildersAndRules_ThrowArgumentNullException_WhenDependenciesAreNull()
    {
        var naming = new NamingConventions();
        var adapterRenderer = ScribanTemplateRenderer.FromFile(AdapterTemplatePath);
        var regRenderer = ScribanTemplateRenderer.FromFile(RegistrationTemplatePath);

        Assert.Throws<ArgumentNullException>(() => new AdapterParameterRule(null!));
        Assert.Throws<ArgumentNullException>(() => new AdapterCodeBuilder(null!, adapterRenderer));
        Assert.Throws<ArgumentNullException>(() => new AdapterCodeBuilder(naming, null!));
        Assert.Throws<ArgumentNullException>(() => new RegistrationCodeBuilder(null!, naming, regRenderer));
        Assert.Throws<ArgumentNullException>(() => new RegistrationCodeBuilder([], null!, regRenderer));
        Assert.Throws<ArgumentNullException>(() => new RegistrationCodeBuilder([], naming, null!));
        Assert.Throws<ArgumentNullException>(() => ScribanTemplateRenderer.FromFile(null!));
        Assert.Throws<ArgumentNullException>(() => adapterRenderer.Render(null!));
    }

    [Fact]
    public void Builders_SupportCustomTxtTemplateFiles()
    {
        var adapterTemplatePath = Path.Combine(Path.GetTempPath(), $"adapter_{Guid.NewGuid():N}.txt");
        var registrationTemplatePath = Path.Combine(Path.GetTempPath(), $"registrar_{Guid.NewGuid():N}.txt");

        try
        {
            File.WriteAllText(
                adapterTemplatePath,
                "// Custom adapter: {{ AdapterName }} : {{ InterfaceFullName }} ({{ for prop in Properties }}{{ prop.Name }}{{ end }})");
            File.WriteAllText(
                registrationTemplatePath,
                "// Custom registrar: adapters={{ Adapters.size }}, commands={{ Commands.size }}");

            var naming = new NamingConventions();
            var adapterCode = new AdapterCodeBuilder(naming, ScribanTemplateRenderer.FromFile(adapterTemplatePath))
                .Build(new AdapterInterfaceMetadata(
                    typeof(ITestActor),
                    [new PropertyMetadata("Score", typeof(int), true, false)]));

            var regCode = new RegistrationCodeBuilder(
                [new AdapterParameterRule(naming), new DirectCastParameterRule()],
                naming,
                ScribanTemplateRenderer.FromFile(registrationTemplatePath))
                .Build(
                    [new AdapterInterfaceMetadata(typeof(ITestActor), [])],
                    [new CommandMetadata(typeof(TestNoArgCommand), [])]);

            Assert.Equal(
                $"// Custom adapter: {naming.GetAdapterName(typeof(ITestActor))} : {TypeNameFormatter.Format(typeof(ITestActor))} (Score)",
                adapterCode);
            Assert.Equal("// Custom registrar: adapters=1, commands=1", regCode);
        }
        finally
        {
            if (File.Exists(adapterTemplatePath)) File.Delete(adapterTemplatePath);
            if (File.Exists(registrationTemplatePath)) File.Delete(registrationTemplatePath);
        }
    }

    [Fact]
    public void ScribanTemplateRenderer_ThrowsFileNotFoundException_WhenTemplateFileDoesNotExist()
    {
        var missingPath = Path.Combine(Path.GetTempPath(), $"missing_{Guid.NewGuid():N}.txt");

        Assert.Throws<FileNotFoundException>(() => ScribanTemplateRenderer.FromFile(missingPath));
    }

    [Fact]
    public void ScribanTemplateRenderer_ThrowsInvalidOperationException_WhenTemplateHasSyntaxErrors()
    {
        var invalidTemplatePath = Path.Combine(Path.GetTempPath(), $"invalid_{Guid.NewGuid():N}.txt");
        try
        {
            File.WriteAllText(invalidTemplatePath, "{{ for item in }}");

            Assert.Throws<InvalidOperationException>(() => ScribanTemplateRenderer.FromFile(invalidTemplatePath));
        }
        finally
        {
            if (File.Exists(invalidTemplatePath)) File.Delete(invalidTemplatePath);
        }
    }
}
