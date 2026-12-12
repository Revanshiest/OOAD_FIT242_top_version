namespace SpaceBattle.Lib;

public sealed record PropertyMetadata(
    string Name,
    Type PropertyType,
    bool CanRead,
    bool CanWrite);

public sealed record AdapterInterfaceMetadata(
    Type InterfaceType,
    IReadOnlyList<PropertyMetadata> Properties);

public sealed record ParameterMetadata(
    int Index,
    Type ParameterType,
    bool IsAdapterInterface,
    string Name = "");

public sealed record CommandMetadata(
    Type CommandType,
    IReadOnlyList<ParameterMetadata> ConstructorParameters);

public sealed record MetadataScanResult(
    IReadOnlyList<CommandMetadata> Commands,
    IReadOnlyList<AdapterInterfaceMetadata> Adapters);
