namespace SpaceBattle.Lib.Test;

public class CodeBuildersTests
{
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
        var code = new AdapterCodeBuilder(naming).Build(metadata);

        var expectedAdapterName = naming.GetAdapterName(typeof(ITestActor));
        var expectedInterface = TypeNameFormatter.Format(typeof(ITestActor));

        Assert.Contains($"public class {expectedAdapterName} : {expectedInterface}", code);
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
            naming).Build([adapter], [mixedCmd, noArgCmd]);

        Assert.Contains("public static class DependencyRegistrar", code);
        Assert.Contains($"\"{naming.GetAdapterIoCKey(typeof(ITestActor))}\"", code);
        Assert.Contains($"new Generated.{naming.GetAdapterName(typeof(ITestActor))}((SpaceBattle.Lib.IUObject)args[0])", code);
        Assert.Contains($"\"{naming.GetCommandIoCKey(typeof(TestActorCommand))}\"", code);
        Assert.Contains($"Ioc.Resolve<{TypeNameFormatter.Format(typeof(ITestActor))}>(\"{naming.GetAdapterIoCKey(typeof(ITestActor))}\", args[0])", code);
        Assert.Contains("(System.Int32)args[1]", code);
        Assert.Contains($"(object[] args) => new {TypeNameFormatter.Format(typeof(TestNoArgCommand))}()", code);
    }

    [Fact]
    public void RegistrationCodeBuilder_ThrowsWhenNoRuleMatches()
    {
        var naming = new NamingConventions();
        var builder = new RegistrationCodeBuilder([], naming);
        var cmd = new CommandMetadata(
            typeof(TestActorCommand),
            [new ParameterMetadata(0, typeof(ITestActor), true)]);

        Assert.Throws<InvalidOperationException>(() => builder.Build([], [cmd]));
    }

    [Fact]
    public void BuildersAndRules_ThrowArgumentNullException_WhenDependenciesAreNull()
    {
        var naming = new NamingConventions();

        Assert.Throws<ArgumentNullException>(() => new AdapterParameterRule(null!));
        Assert.Throws<ArgumentNullException>(() => new AdapterCodeBuilder(null!));
        Assert.Throws<ArgumentNullException>(() => new RegistrationCodeBuilder(null!, naming));
        Assert.Throws<ArgumentNullException>(() => new RegistrationCodeBuilder([], null!));
    }
}
