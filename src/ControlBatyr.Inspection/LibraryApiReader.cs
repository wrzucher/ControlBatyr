using System.Collections.Immutable;
using System.Reflection;
using static ControlBatyr.Inspection.ApiMetadata;

namespace ControlBatyr.Inspection;

internal sealed class LibraryApiReader(string? documentDirectory, Assembly requirementAssembly)
{
    private const BindingFlags DeclaredPublic = BindingFlags.Public | BindingFlags.Instance
        | BindingFlags.Static | BindingFlags.DeclaredOnly;
    private readonly HashSet<Type> models = [];
    private readonly ILookup<(Type, string), MethodInfo> requirements = RequirementLinks.Find(requirementAssembly.GetTypes())
        .ToLookup(item => (Definition(item.Manager), item.Operation), item => item.Test);

    internal BusinessApiModel Read(Assembly[] assemblies)
    {
        var api = new ApiMetadata(documentDirectory, models);
        var types = assemblies.Distinct().SelectMany(assembly => assembly.GetTypes()).Where(type => type.IsVisible)
            .OrderBy(type => type.FullName, StringComparer.Ordinal).ThenBy(type => type.Assembly.FullName, StringComparer.Ordinal)
            .ToArray();
        var domains = types.Where(type => (type.IsClass || type.IsInterface) && !IsModel(type)
                && !type.BaseType.IsType("System.MulticastDelegate"))
            .Select(type => (Type: type, Members: Members(type).ToArray())).Where(domain => domain.Members.Length > 0).ToArray();
        foreach (var type in types.Where(IsModel).Concat(domains.SelectMany(domain => domain.Members).SelectMany(Signature)))
        {
            Discover(type);
        }
        return new([.. domains.Select(domain => new BusinessDomain(DisplayName(domain.Type), TypeNode(domain.Type),
                [.. domain.Members.Select(member => Operation(domain.Type, member))], [], []))],
            [.. models.OrderBy(type => type.FullName, StringComparer.Ordinal).ThenBy(type => type.Assembly.FullName, StringComparer.Ordinal)
                .Select(type => api.Model(type, owner => [.. AssemblyReader.MethodsOf(owner)
                    .Where(method => method.DeclaringType == owner).Select(method => Operation(owner, method))])
                    with { Node = TypeNode(type) })], []);

        BusinessNode TypeNode(Type type) => api.Node(type) with { Name = TypeName(type) };

        BusinessOperation Operation(Type owner, MemberInfo member)
        {
            var name = member is ConstructorInfo ? DisplayName(owner) : member.Name;
            if (member is MethodInfo { IsGenericMethod: true } method)
            {
                name += GenericArguments(method.GetGenericArguments());
            }
            var parameters = Parameters(member).Select(parameter => new BusinessParameter(parameter.Name!,
                api.Reference(parameter.ParameterType, NullableMetadata.Create(parameter), TupleNames(parameter)),
                api.Tag(member, "param", parameter.Name)));
            var result = member switch
            {
                MethodInfo item => api.Reference(item.ReturnType, NullableMetadata.Create(item.ReturnParameter), TupleNames(item.ReturnParameter)),
                PropertyInfo item => api.Reference(item.PropertyType, NullableMetadata.Create(item), TupleNames(item)),
                _ => new TypeReference("void", null, [], "")
            };
            var tests = requirements[(owner, member is ConstructorInfo ? name : member.Name)]
                .Distinct().Select(test => new BusinessRequirement(api.Node(test)));
            return new(api.Node(member) with { Name = name }, [.. parameters], result,
                api.Tag(member, member is PropertyInfo ? "value" : "returns"), [.. tests], []);
        }
    }

    private static IEnumerable<MemberInfo> Members(Type type) =>
        type.GetConstructors(DeclaredPublic).Cast<MemberInfo>()
            .Concat(type.GetMethods(DeclaredPublic).Where(method => !method.IsSpecialName
                || method.Name.StartsWith("op_", StringComparison.Ordinal)))
            .Concat(type.GetProperties(DeclaredPublic))
            .OrderBy(member => member.MetadataToken);

    private static ParameterInfo[] Parameters(MemberInfo member) => member switch
    {
        MethodBase method => method.GetParameters(),
        PropertyInfo property => property.GetIndexParameters(),
        _ => []
    };

    private static IEnumerable<Type> Signature(MemberInfo member)
    {
        foreach (var parameter in Parameters(member))
        {
            yield return parameter.ParameterType;
        }
        if (member is MethodInfo method) yield return method.ReturnType;
        if (member is PropertyInfo property) yield return property.PropertyType;
    }

    private void Discover(Type type)
    {
        if (type.HasElementType)
        {
            Discover(type.GetElementType()!);
            return;
        }
        if (type.IsGenericType)
        {
            foreach (var argument in type.GetGenericArguments()) Discover(argument);
            type = Definition(type);
        }
        if (type.IsGenericParameter || !type.IsVisible || Framework(type) || !IsModel(type) || !models.Add(type) || type.IsEnum)
        {
            return;
        }
        foreach (var dependency in DataOf(type).Select(MemberType).Concat(Members(type).SelectMany(Signature)))
        {
            Discover(dependency);
        }
    }

    private static Type Definition(Type type) => type.IsGenericType ? type.GetGenericTypeDefinition() : type;

    private static bool IsModel(Type type) => type.IsValueType || IsRecord(type);

    private static string TypeName(Type type) => DisplayName(type) + GenericArguments(type.GetGenericArguments());

    private static string GenericArguments(Type[] arguments) => arguments.Length == 0 ? ""
        : "&lt;" + string.Join(", ", arguments.Select(argument => argument.Name)) + "&gt;";
}
