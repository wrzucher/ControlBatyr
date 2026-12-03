using System.Collections.Immutable;
using System.Reflection;
using static ControlBatyr.Inspection.ApiMetadata;

namespace ControlBatyr.Inspection;

internal sealed class LibraryApiReader(string? documentDirectory, IEnumerable<Type> requirementTypes)
{
    private const BindingFlags DeclaredPublic = BindingFlags.Public | BindingFlags.Instance
        | BindingFlags.Static | BindingFlags.DeclaredOnly;
    private readonly HashSet<Type> models = [];
    private readonly ILookup<(Type Type, string Member), MethodInfo> requirements = RequirementLinks.Find(requirementTypes)
        .ToLookup(item => (Type: Definition(item.Manager), Member: item.Operation), item => item.Test);

    internal BusinessApiModel Read(Assembly[] assemblies)
    {
        var api = new ApiMetadata(documentDirectory, models);
        var types = assemblies.Distinct().SelectMany(assembly => assembly.GetTypes()).Where(type => type.IsVisible)
            .OrderBy(type => type.FullName, StringComparer.Ordinal).ThenBy(type => type.Assembly.FullName, StringComparer.Ordinal)
            .ToArray();
        var domains = types.Where(type => (type.IsClass || type.IsInterface) && !IsModel(type)
                && !type.BaseType.IsType("System.MulticastDelegate"))
            .Select(type => (Type: type, Members: Members(type).ToArray())).ToArray();
        foreach (var type in types.Where(IsModel).Concat(domains.SelectMany(domain => domain.Members).SelectMany(Signature)))
        {
            Discover(type);
        }
        var model = new BusinessApiModel([.. domains.Select(domain => new BusinessDomain(TypeName(domain.Type), TypeNode(domain.Type),
                [.. domain.Members.Select(member => Operation(domain.Type, member))], [], [])
                { FileStem = DisplayName(domain.Type) })],
            [.. models.OrderBy(type => type.FullName, StringComparer.Ordinal).ThenBy(type => type.Assembly.FullName, StringComparer.Ordinal)
                .Select(type => api.Model(type, ModelOperations, member => Tests(type, member.Name))
                    with { Node = TypeNode(type) })], []);
        ValidateRequirements(model);
        return model;

        BusinessNode TypeNode(Type type) => api.Node(type) with { Name = TypeName(type) };

        ImmutableArray<BusinessOperation> ModelOperations(Type owner)
        {
            var methods = AssemblyReader.MethodsOf(owner).Where(method => method.DeclaringType == owner);
            var data = DataOf(owner).ToHashSet();
            var linked = Members(owner).Where(member => !data.Contains(member)
                && requirements.Contains((owner, MemberName(owner, member))));
            return [.. methods.Cast<MemberInfo>().Union(linked).Select(member => Operation(owner, member))];
        }

        ImmutableArray<BusinessRequirement> Tests(Type owner, string member)
        {
            var tests = requirements[(owner, member)];
            return tests.Any() ? [.. tests.Distinct().Select(test => new BusinessRequirement(api.Node(test)))] : default;
        }

        BusinessOperation Operation(Type owner, MemberInfo member)
        {
            var memberName = MemberName(owner, member);
            var name = memberName;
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
            var tests = Tests(owner, memberName);
            return new(api.Node(member) with { Name = name }, [.. parameters], result,
                api.Tag(member, member is PropertyInfo ? "value" : "returns"), tests.IsDefault ? [] : tests, []);
        }
    }

    private void ValidateRequirements(BusinessApiModel model)
    {
        var domainMembers = model.Domains.SelectMany(domain => domain.Operations
            .Select(operation => (OwnerId: domain.Node.Id, operation.Node, operation.Requirements)));
        var modelMembers = model.Models.SelectMany(item => item.Methods
            .Select(method => (OwnerId: item.Node.Id, method.Node, method.Requirements))
            .Concat(item.Properties.Select(property => (OwnerId: item.Node.Id, property.Node, property.Requirements)))
            .Concat(item.Values.Select(value => (OwnerId: item.Node.Id, value.Node, value.Requirements))));
        var documented = domainMembers.Concat(modelMembers).Where(member => !member.Requirements.IsDefaultOrEmpty)
            .SelectMany(member => member.Requirements.Select(test => (member.OwnerId, member.Node.Id, TestId: test.Node.Id)))
            .ToHashSet();

        var missing = new List<string>();
        foreach (var group in requirements)
        {
            var (owner, name) = group.Key;
            var ownerId = Id(owner);
            var memberIds = Members(owner).Concat(DataOf(owner)).Where(member => MemberName(owner, member) == name)
                .Select(Id).Distinct().ToArray();
            foreach (var test in group.Distinct())
            {
                var testId = Id(test);
                if (!memberIds.Any(id => documented.Contains((ownerId, id, testId))))
                {
                    missing.Add($"{test.DeclaringType!.FullName}.{test.Name} targets {owner.FullName}.{name}");
                }
            }
        }
        if (missing.Count > 0)
        {
            throw new InvalidOperationException("Undocumented requirement links: " + string.Join(", ", missing) + ".");
        }
    }

    private static string MemberName(Type owner, MemberInfo member) => member is ConstructorInfo ? DisplayName(owner) : member.Name;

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
