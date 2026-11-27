using System.Text;

namespace SpaceBattle.Lib;

/// <summary>
/// Formats CLR <see cref="Type"/> instances into valid C# type syntax for code generation.
/// </summary>
public static class TypeNameFormatter
{
    public static string Format(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);

        if (type == typeof(void))
        {
            return "void";
        }

        if (type.IsGenericParameter)
        {
            return type.Name;
        }

        if (Nullable.GetUnderlyingType(type) is { } underlyingNullable)
        {
            return $"{Format(underlyingNullable)}?";
        }

        if (type.IsArray)
        {
            var elementName = Format(type.GetElementType()!);
            var commas = new string(',', type.GetArrayRank() - 1);
            return $"{elementName}[{commas}]";
        }

        var nestingChain = new List<Type>();
        for (var current = type; current is not null; current = current.DeclaringType)
        {
            nestingChain.Add(current);
        }
        nestingChain.Reverse();

        var allGenericArgs = type.IsGenericType ? type.GetGenericArguments() : [];
        var consumedArgs = 0;
        var sb = new StringBuilder();

        for (int i = 0; i < nestingChain.Count; i++)
        {
            var part = nestingChain[i];
            if (i == 0)
            {
                if (!string.IsNullOrEmpty(part.Namespace))
                {
                    sb.Append(part.Namespace);
                    sb.Append('.');
                }
            }
            else
            {
                sb.Append('.');
            }

            sb.Append(StripGenericArity(part.Name));

            var totalArgsAtLevel = part.IsGenericType ? part.GetGenericArguments().Length : 0;
            var ownArgsCount = totalArgsAtLevel - consumedArgs;
            if (ownArgsCount > 0 && consumedArgs + ownArgsCount <= allGenericArgs.Length)
            {
                sb.Append('<');
                for (int j = 0; j < ownArgsCount; j++)
                {
                    if (j > 0)
                    {
                        sb.Append(", ");
                    }
                    sb.Append(Format(allGenericArgs[consumedArgs + j]));
                }
                sb.Append('>');
                consumedArgs += ownArgsCount;
            }
        }

        return sb.ToString();
    }

    private static string StripGenericArity(string name)
    {
        var tickIndex = name.IndexOf('`');
        return tickIndex >= 0 ? name[..tickIndex] : name;
    }
}
