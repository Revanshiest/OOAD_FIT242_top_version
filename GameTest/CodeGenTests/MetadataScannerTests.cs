namespace SpaceBattle.Lib.Test;

public class MetadataScannerTests
{
    public interface ISampleEntity
    {
        int Health { get; set; }
        string Name { get; }
    }

    public interface IInterfaceWithMethod
    {
        int Value { get; }
        void DoSomething();
    }

    public interface IWriteOnlyEntity
    {
        int WriteOnly { set; }
    }

    public class WriteOnlyCommand : ICommand
    {
        public WriteOnlyCommand(IWriteOnlyEntity entity) { }
        public void Execute() { }
    }

    public abstract class AbstractSampleCommand : ICommand
    {
        public abstract void Execute();
    }

    public class NotACommandSuffix : ICommand
    {
        public void Execute() { }
    }

    public class SampleZeroParamCommand : ICommand
    {
        public void Execute() { }
    }

    public class PrivateCtorCommand : ICommand
    {
        private PrivateCtorCommand() { }
        public void Execute() { }
    }

    public class SampleMixedCommand : ICommand
    {
        public SampleMixedCommand(
            ISampleEntity entity,
            int delta,
            IEnumerable<ICommand> subCommands,
            IInterfaceWithMethod service)
        {
        }

        public void Execute() { }
    }

    [Fact]
    public void Scan_FiltersAndExtractsCommandsAndAdaptersCorrectly()
    {
        var scanner = new MetadataScanner();
        var result = scanner.Scan(typeof(SampleMixedCommand).Assembly);

        Assert.DoesNotContain(result.Commands, c => c.CommandType == typeof(AbstractSampleCommand));
        Assert.DoesNotContain(result.Commands, c => c.CommandType == typeof(NotACommandSuffix));
        Assert.DoesNotContain(result.Commands, c => c.CommandType == typeof(PrivateCtorCommand));

        var zeroParam = Assert.Single(result.Commands, c => c.CommandType == typeof(SampleZeroParamCommand));
        Assert.Empty(zeroParam.ConstructorParameters);

        var mixed = Assert.Single(result.Commands, c => c.CommandType == typeof(SampleMixedCommand));
        Assert.Equal(4, mixed.ConstructorParameters.Count);
        Assert.True(mixed.ConstructorParameters[0].IsAdapterInterface);
        Assert.False(mixed.ConstructorParameters[1].IsAdapterInterface);
        Assert.False(mixed.ConstructorParameters[2].IsAdapterInterface);
        Assert.False(mixed.ConstructorParameters[3].IsAdapterInterface);

        var sampleAdapter = Assert.Single(result.Adapters, a => a.InterfaceType == typeof(ISampleEntity));
        Assert.Equal(2, sampleAdapter.Properties.Count);

        Assert.DoesNotContain(result.Adapters, a => a.InterfaceType == typeof(IInterfaceWithMethod));
        Assert.DoesNotContain(result.Adapters, a => a.InterfaceType == typeof(IEnumerable<ICommand>));
    }

    [Fact]
    public void IsAdapterInterface_ExcludesInfrastructureInterfaces()
    {
        Assert.False(MetadataScanner.IsAdapterInterface(typeof(App.ICommand)));
        Assert.False(MetadataScanner.IsAdapterInterface(typeof(ICommand)));
        Assert.False(MetadataScanner.IsAdapterInterface(typeof(IUObject)));
        Assert.False(MetadataScanner.IsAdapterInterface(typeof(IHandler)));
        Assert.False(MetadataScanner.IsAdapterInterface(typeof(IStrategy)));
        Assert.False(MetadataScanner.IsAdapterInterface(typeof(IInjectable)));
        Assert.True(MetadataScanner.IsAdapterInterface(typeof(IMovable)));
    }

    [Fact]
    public void Scan_RespectsAdditionalExcludedInterfaces()
    {
        var scanner = new MetadataScanner(additionalExcludedInterfaces: [typeof(ISampleEntity)]);
        var result = scanner.Scan(typeof(SampleMixedCommand).Assembly);

        var mixed = Assert.Single(result.Commands, c => c.CommandType == typeof(SampleMixedCommand));
        Assert.False(mixed.ConstructorParameters[0].IsAdapterInterface);
        Assert.DoesNotContain(result.Adapters, a => a.InterfaceType == typeof(ISampleEntity));
    }

    [Fact]
    public void Scan_CoversCustomFilterSystemExactAndWriteOnlyProperty()
    {
        Assert.False(MetadataScanner.IsAdapterInterface(typeof(IFormatProvider)));

        var globalInterfaceAsm = new RuntimeCompiler().Compile(["public interface IGlobalRole { int X { get; } }"]);
        var globalInterface = globalInterfaceAsm.GetType("IGlobalRole")!;
        Assert.True(MetadataScanner.IsAdapterInterface(globalInterface));

        var customScanner = new MetadataScanner(customAdapterFilter: t => t == typeof(IWriteOnlyEntity));
        var result = customScanner.Scan(typeof(WriteOnlyCommand).Assembly);

        var writeOnlyAdapter = Assert.Single(result.Adapters);
        Assert.Equal(typeof(IWriteOnlyEntity), writeOnlyAdapter.InterfaceType);
        var prop = Assert.Single(writeOnlyAdapter.Properties);
        Assert.False(prop.CanRead);
        Assert.True(prop.CanWrite);
    }
}
