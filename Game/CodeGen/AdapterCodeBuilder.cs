using System.Text;

namespace SpaceBattle.Lib;

/// <summary>
/// Generates C# source code for a single adapter class implementing a role interface over <see cref="IUObject"/>.
/// </summary>
public sealed class AdapterCodeBuilder : IAdapterCodeBuilder
{
    private readonly INamingConventions _naming;

    public AdapterCodeBuilder(INamingConventions naming)
    {
        _naming = naming ?? throw new ArgumentNullException(nameof(naming));
    }

    public string Build(AdapterInterfaceMetadata adapter)
    {
        ArgumentNullException.ThrowIfNull(adapter);

        var adapterName = _naming.GetAdapterName(adapter.InterfaceType);
        var interfaceFullName = TypeNameFormatter.Format(adapter.InterfaceType);
        var uObjectFullName = TypeNameFormatter.Format(typeof(IUObject));

        var sb = new StringBuilder();
        sb.AppendLine("using System;");
        sb.AppendLine("using App;");
        sb.AppendLine();
        sb.AppendLine("namespace Generated");
        sb.AppendLine("{");
        sb.AppendLine($"    public class {adapterName} : {interfaceFullName}");
        sb.AppendLine("    {");
        sb.AppendLine($"        private readonly {uObjectFullName} _item;");
        sb.AppendLine();
        sb.AppendLine($"        public {adapterName}({uObjectFullName} obj)");
        sb.AppendLine("        {");
        sb.AppendLine("            _item = obj;");
        sb.AppendLine("        }");

        foreach (var prop in adapter.Properties)
        {
            if (!prop.CanRead && !prop.CanWrite)
            {
                continue;
            }

            var propTypeName = TypeNameFormatter.Format(prop.PropertyType);
            sb.AppendLine();
            sb.AppendLine($"        public {propTypeName} {prop.Name}");
            sb.AppendLine("        {");

            if (prop.CanRead)
            {
                var getKey = _naming.GetPropertyGetKey(prop.Name);
                sb.AppendLine($"            get => Ioc.Resolve<{propTypeName}>(\"{getKey}\", _item);");
            }

            if (prop.CanWrite)
            {
                var setKey = _naming.GetPropertySetKey(prop.Name);
                sb.AppendLine($"            set => Ioc.Resolve<App.ICommand>(\"{setKey}\", _item, value).Execute();");
            }

            sb.AppendLine("        }");
        }

        sb.AppendLine("    }");
        sb.AppendLine("}");

        return sb.ToString();
    }
}
