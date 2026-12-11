using System.Reflection;

namespace SpaceBattle.Lib;

public interface IMetadataScanner
{
    MetadataScanResult Scan(Assembly assembly);
}
