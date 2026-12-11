namespace SpaceBattle.Lib.Test;

public class NamingConventionsTests
{
    private readonly INamingConventions _naming = new NamingConventions();

    public class NestedCommand : ICommand
    {
        public void Execute() { }
    }

    [Fact]
    public void GetCommandName_ReplacesDotsAndPlusWithUnderscores()
    {
        Assert.Equal("SpaceBattle_Lib_MoveCommand", _naming.GetCommandName(typeof(MoveCommand)));
        Assert.Equal(
            "SpaceBattle_Lib_Test_NamingConventionsTests_NestedCommand",
            _naming.GetCommandName(typeof(NestedCommand)));
    }

    [Fact]
    public void GetCommandIoCKey_ReturnsExpectedFormat()
    {
        Assert.Equal("Commands.SpaceBattle_Lib_MoveCommand", _naming.GetCommandIoCKey(typeof(MoveCommand)));
    }

    [Fact]
    public void GetAdapterName_And_IoCKey_ReturnExpectedFormat()
    {
        Assert.Equal("SpaceBattle_Lib_IMovableAdapter", _naming.GetAdapterName(typeof(IMovable)));
        Assert.Equal("Adapter.SpaceBattle_Lib_IMovable", _naming.GetAdapterIoCKey(typeof(IMovable)));
    }

    [Fact]
    public void GetAdapterFactoryName_And_IoCKey_ReturnExpectedFormat()
    {
        Assert.Equal("SpaceBattle_Lib_IMovableAdapterFactory", _naming.GetAdapterFactoryName(typeof(IMovable)));
        Assert.Equal("AdapterFactory.SpaceBattle_Lib_IMovable", _naming.GetAdapterFactoryIoCKey(typeof(IMovable)));
    }

    [Fact]
    public void GetPropertyKeys_ReturnExpectedFormat()
    {
        Assert.Equal("Properties.Location", _naming.GetPropertyGetKey("Location"));
        Assert.Equal("Properties.Location.Set", _naming.GetPropertySetKey("Location"));
    }

    [Fact]
    public void GetCommandName_HandlesTypeWithNullFullName()
    {
        var genericParam = typeof(List<>).GetGenericArguments()[0];
        Assert.Equal("T", _naming.GetCommandName(genericParam));
    }
}
