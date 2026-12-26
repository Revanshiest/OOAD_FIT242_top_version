using App;
using App.Scopes;
using SpaceBattle.Lib;

namespace SpaceBattle.Server.Host;

public static class HostComposition
{
    public static readonly IReadOnlySet<string> DefaultAllowedProperties =
        new HashSet<string>(StringComparer.Ordinal) { "Pos", "Speed", "Angle" };

    public static object InitializeServerScope()
    {
        new InitCommand().Execute();
        var serverScope = Ioc.Resolve<object>("IoC.Scope.Create");
        var previousScope = GetCurrentScope();
        SetCurrentScope(serverScope);
        try
        {
            RegisterPropertyAccess("Pos", allowSet: true);
            RegisterPropertyAccess("Speed", allowSet: false);
            RegisterPropertyAccess("Angle", allowSet: true);

            var naming = new NamingConventions();
            var templatesDir = Path.Combine(AppContext.BaseDirectory, "CodeGen", "Templates");
            new RegisterGeneratedDependenciesCommand(
                typeof(MoveCommand).Assembly,
                new MetadataScanner(),
                new AdapterCodeBuilder(
                    naming,
                    ScribanTemplateRenderer.FromFile(Path.Combine(templatesDir, "AdapterTemplate.txt"))),
                new RegistrationCodeBuilder(
                    [new AdapterParameterRule(naming), new DirectCastParameterRule()],
                    naming,
                    ScribanTemplateRenderer.FromFile(Path.Combine(templatesDir, "RegistrationTemplate.txt"))),
                new RuntimeCompiler()).Execute();
        }
        finally
        {
            SetCurrentScope(previousScope);
        }

        return serverScope;
    }

    public static object CreateGameScope(object serverScope)
    {
        var previousScope = GetCurrentScope();
        SetCurrentScope(serverScope);
        try
        {
            return Ioc.Resolve<object>("IoC.Scope.Create");
        }
        finally
        {
            SetCurrentScope(previousScope);
        }
    }

    public static object? GetCurrentScope()
    {
        try
        {
            return Ioc.Resolve<object>("IoC.Scope.Current");
        }
        catch
        {
            return null;
        }
    }

    public static void SetCurrentScope(object? scope)
    {
        if (scope is null)
        {
            Ioc.Resolve<App.ICommand>("IoC.Scope.Current.Clear").Execute();
            return;
        }

        Ioc.Resolve<App.ICommand>("IoC.Scope.Current.Set", scope).Execute();
    }

    private static void RegisterPropertyAccess(string propertyName, bool allowSet)
    {
        Ioc.Resolve<App.ICommand>(
            "IoC.Register",
            $"Properties.{propertyName}",
            (object[] args) => ((IUObject)args[0]).getProperty(propertyName)).Execute();

        if (allowSet)
        {
            Ioc.Resolve<App.ICommand>(
                "IoC.Register",
                $"Properties.{propertyName}.Set",
                (object[] args) => new GameUObjectSetPropertyCommand((IUObject)args[0], propertyName, args[1])).Execute();
        }
    }
}
