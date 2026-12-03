using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace ControlBatyr.Inspection;

internal sealed class ApiMetadata(string? documentDirectory, HashSet<Type> models)
{
    private const BindingFlags PublicMembers = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;
    private readonly XmlComments comments = new();

    internal string Tag(MemberInfo member, string tag, string? name = null) => comments.Tag(member, tag, name);

    internal BusinessNode Node(MemberInfo member)
    {
        var source = documentDirectory is null ? null : SourceFiles.Find(member);
        return new(Id(member), member is Type item ? DisplayName(item) : member.Name,
            comments.Summary(member), comments.Tag(member, "remarks"), source is null ? null
                : Path.GetRelativePath(Path.GetFullPath(documentDirectory!), source).Replace('\\', '/'));
    }

    internal static string Id(MemberInfo member)
    {
        return "A:" + member.Module.Assembly.GetName().Name + "|" + XmlComments.Id(member);
    }

    internal BusinessModel Model(Type type, Func<Type, ImmutableArray<BusinessOperation>> operations,
        Func<MemberInfo, ImmutableArray<BusinessRequirement>>? requirements = null)
    {
        var node = Node(type);
        if (type.IsEnum)
        {
            var values = type.GetFields(BindingFlags.Public | BindingFlags.Static)
                .OrderBy(field => Convert.ToDecimal(field.GetRawConstantValue(), CultureInfo.InvariantCulture))
                .ThenBy(field => field.MetadataToken).Select(field => new BusinessEnumValue(Node(field),
                    Convert.ToString(field.GetRawConstantValue(), CultureInfo.InvariantCulture)!)
                    { Requirements = requirements?.Invoke(field) ?? default }).ToImmutableArray();
            return new(node, true, [], [], values);
        }
        var properties = DataOf(type).Select(member =>
        {
            var info = member is PropertyInfo property ? NullableMetadata.Create(property) : NullableMetadata.Create((FieldInfo)member);
            return new BusinessProperty(Node(member), Reference(info.Type, info, TupleNames(member)), Computed(member))
                { Requirements = requirements?.Invoke(member) ?? default };
        }).ToImmutableArray();
        return new(node, false, properties, operations(type), [])
        {
            IsRecord = IsRecord(type)
        };
    }

    internal static bool IsRecord(Type type) => type.GetMethod("<Clone>$", BindingFlags.Public | BindingFlags.Instance) is not null
                || type.GetMethods(BindingFlags.NonPublic | BindingFlags.Instance).SingleOrDefault(method => method.Name == "PrintMembers"
                    && method.GetParameters() is [var parameter] && parameter.ParameterType.IsType("System.Text.StringBuilder"))
                    ?.HasAttribute<CompilerGeneratedAttribute>() == true;

    internal static Queue<string?>? TupleNames(ICustomAttributeProvider provider)
    {
        var attributes = provider switch
        {
            MemberInfo member => member.CustomAttributes,
            ParameterInfo parameter => parameter.CustomAttributes,
            _ => []
        };
        var attribute = attributes.SingleOrDefault(item => item.AttributeType.IsType("System.Runtime.CompilerServices.TupleElementNamesAttribute"));
        return attribute is null ? null : new(((IEnumerable<CustomAttributeTypedArgument>)attribute.ConstructorArguments[0].Value!)
            .Select(item => (string?)item.Value));
    }

    internal TypeReference Reference(Type type, NullableMetadata? info = null, Queue<string?>? tupleNames = null)
    {
        if (type.IsByRef || type.IsPointer)
        {
            return Reference(type.GetElementType()!, info?.ElementType, tupleNames);
        }
        if (type.IsArray)
        {
            return new("", null, [Reference(type.GetElementType()!, info?.ElementType, tupleNames)],
                "[" + new string(',', type.GetArrayRank() - 1) + "]" + NullableSuffix(type, info));
        }
        if (MetadataTypes.NullableUnderlyingType(type) is { } underlying)
        {
            return new("", null, [Reference(underlying, info, tupleNames)], "?");
        }
        var definition = type.IsGenericType ? type.GetGenericTypeDefinition() : type;
        if (type.IsGenericType && definition.FullName!.StartsWith("System.ValueTuple`", StringComparison.Ordinal))
        {
            var types = type.GetGenericArguments();
            var count = TupleElementCount(type);
            var names = Enumerable.Range(0, count).Select(_ => tupleNames?.Count > 0 ? tupleNames.Dequeue() : null).ToArray();
            var elements = types.Select((argument, index) => Reference(argument,
                info?.GenericTypeArguments.ElementAtOrDefault(index), tupleNames)).ToArray();
            // The eighth CLR argument holds the remaining elements of a long tuple.
            var flattened = types.Length == 8 ? elements.Take(7).Concat(elements[7].Arguments) : elements.AsEnumerable();
            return new("(", null, [.. flattened.Select((element, index) => names[index] is { } name
                ? new TypeReference("", null, [element], " " + name) : element)], "");
        }
        return new(type.IsType("System.Void") ? "void" : DisplayName(type), models.Contains(definition) ? Id(definition) : null,
            type.IsGenericType ? [.. type.GetGenericArguments().Select((argument, index) =>
                Reference(argument, info?.GenericTypeArguments.ElementAtOrDefault(index), tupleNames))] : [], NullableSuffix(type, info));
    }

    private static int TupleElementCount(Type type)
    {
        var arguments = type.GetGenericArguments();
        return arguments.Length == 8 ? 7 + TupleElementCount(arguments[7]) : arguments.Length;
    }

    internal static bool Framework(Type type)
    {
        return type.Assembly.GetType("System.Object") is not null
        || type.Assembly.GetName().Name?.StartsWith("System.", StringComparison.Ordinal) == true;
    }

    internal static IEnumerable<MemberInfo> DataOf(Type type)
    {
        return type.GetProperties(PublicMembers)
            .Where(property => property.GetMethod?.IsPublic == true && property.GetIndexParameters().Length == 0)
            .Cast<MemberInfo>().Concat(type.GetFields(PublicMembers)).OrderBy(member => member.MetadataToken);
    }

    internal static Type MemberType(MemberInfo member)
    {
        return member is PropertyInfo property
            ? property.PropertyType : ((FieldInfo)member).FieldType;
    }

    private static bool Computed(MemberInfo member)
    {
        return member is PropertyInfo property
            && property.SetMethod is null && !property.GetMethod!.HasAttribute<CompilerGeneratedAttribute>();
    }

    internal static string DisplayName(Type type)
    {
        return type.IsType("System.String") ? "string"
            : type.IsType("System.Boolean") ? "bool" : type.IsType("System.Decimal") ? "decimal"
            : type.IsType("System.Int32") ? "int" : type.IsType("System.Int64") ? "long"
            : type.IsType("System.Int16") ? "short" : type.IsType("System.Byte") ? "byte"
            : type.IsType("System.UInt32") ? "uint" : type.IsType("System.UInt64") ? "ulong"
            : type.IsType("System.UInt16") ? "ushort" : type.IsType("System.SByte") ? "sbyte"
            : type.IsType("System.Single") ? "float" : type.IsType("System.Double") ? "double"
            : type.IsType("System.Char") ? "char" : type.IsType("System.Object") ? "object" : type.Name.Split('`')[0];
    }

    private static string NullableSuffix(Type type, NullableMetadata? info)
    {
        return !type.IsValueType && info?.ReadState == NullabilityState.Nullable ? "?" : "";
    }
}
