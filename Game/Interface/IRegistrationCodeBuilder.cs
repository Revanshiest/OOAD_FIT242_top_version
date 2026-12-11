namespace SpaceBattle.Lib;

public interface IRegistrationCodeBuilder
{
    string Build(
        IReadOnlyList<AdapterInterfaceMetadata> adapters,
        IReadOnlyList<CommandMetadata> commands);
}
