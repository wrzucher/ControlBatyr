using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;
using static ControlBatyr.Inspection.ApiMetadata;

namespace ControlBatyr.Inspection;

internal sealed class AssemblyReader
{
    private const BindingFlags PublicMembers = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;
    private readonly HashSet<Type> models = [];
    private readonly ApiMetadata api;
    private readonly Domain[] domains;
    private readonly Connection[] connections;
    private readonly HashSet<Type> suppliedPublishers;
    private readonly (Type Manager, string Operation, MethodInfo Test)[] requirements;

    private sealed record Domain(Type Manager, Type[] Publishers, Type[] RecordEvents, HashSet<Type> Models)
    {
        internal string Name => Manager.Name.EndsWith("Manager", StringComparison.Ordinal) ? Manager.Name[..^7] : Manager.Name;
    }

    internal AssemblyReader(Assembly[] assemblies, string? documentDirectory)
    {
        api = new(documentDirectory, models);
        var types = assemblies.Distinct().OrderBy(assembly => assembly.FullName, StringComparer.Ordinal)
            .SelectMany(assembly => assembly.GetTypes().OrderBy(type => type.MetadataToken))
            .Where(type => !Excluded(type)).ToArray();
        requirements = RequirementLinks.Find(types).ToArray();
        suppliedPublishers = types.Where(type => type.IsPublisher()).ToHashSet();
        domains = types.Where(type => type.HasAttribute<ManagerAttribute>()).Select(manager =>
        {
            models.Clear();
            DiscoverMethods(manager);
            var publishers = types.Where(type => type.PublisherManagers().Contains(manager)).ToArray();
            if (publishers.FirstOrDefault(type => type.PublisherManagers().Count() != 1) is { } shared)
            {
                throw new InvalidOperationException($"Event publisher {shared.FullName} must have exactly one [EventPublisher<TManager>] domain in the supplied assemblies.");
            }
            foreach (var parameter in publishers.SelectMany(EventsOf).SelectMany(EventParameters))
            {
                Discover(parameter.ParameterType);
            }
            var recordEvents = types.Where(type => EventManagers(type).Contains(manager)).ToArray();
            foreach (var item in recordEvents)
            {
                if (EventManagers(item).Count() != 1)
                {
                    throw new InvalidOperationException($"Event {item.FullName} must have exactly one [Event<TManager>] domain in the supplied assemblies.");
                }
                Discover(item);
            }
            return new Domain(manager, publishers, recordEvents, [.. models]);
        }).ToArray();
        models.Clear();
        models.UnionWith(domains.SelectMany(domain => domain.Models));
        connections = Connection.Find(assemblies);
        foreach (var connection in connections)
        {
            if (domains.Count(domain => domain.Publishers.Contains(connection.Publisher)) != 1
                || domains.Count(domain => domain.Manager == connection.Manager) != 1)
            {
                throw new InvalidOperationException($"Connection {connection.Method.Name} needs one publisher domain and one target manager domain in the supplied assemblies.");
            }
        }
    }

    internal BusinessApiModel Read()
    {
        var domainNodes = domains.Select(DomainModel).ToImmutableArray();
        var modelNodes = models.OrderBy(type => type.Assembly.FullName, StringComparer.Ordinal)
            .ThenBy(type => type.MetadataToken).Select(type => api.Model(type, Operations)).ToImmutableArray();
        var connectionNodes = connections.Select(connection => new BusinessConnection(
            api.Node(connection.Method),
            Id(connection.Event), Id(connection.Manager))).ToImmutableArray();
        return new(domainNodes, modelNodes, connectionNodes);
    }

    private BusinessDomain DomainModel(Domain domain)
    {
        var publishers = domain.Publishers.Select(publisher => new BusinessPublisher(api.Node(publisher),
            [.. EventsOf(publisher).Select(item => new BusinessEvent(api.Node(item), Payloads(item)))]));
        return new(domain.Name, api.Node(domain.Manager), Operations(domain.Manager), [.. publishers],
            [.. domain.RecordEvents.Select(type => new BusinessEvent(api.Node(type), [api.Reference(type)]))]);
    }

    private ImmutableArray<BusinessOperation> Operations(Type type)
    {
        return [.. MethodsOf(type).Select(method => Operation(type, method))];
    }

    private BusinessOperation Operation(Type owner, MethodInfo method)
    {
        var result = ReturnType(method.ReturnType);
        var info = NullableMetadata.Create(method.ReturnParameter);
        var node = api.Node(method);
        var name = method.Name;
        if (result != method.ReturnType)
        {
            if (name.EndsWith("Async", StringComparison.Ordinal))
            {
                name = name[..^5];
            }
            info = info.GenericTypeArguments.FirstOrDefault() ?? info;
        }
        if (method.IsGenericMethod)
        {
            name += "&lt;" + string.Join(", ", method.GetGenericArguments().Select(argument => argument.Name)) + "&gt;";
        }
        var parameters = ParametersOf(method).Select(parameter => new BusinessParameter(parameter.Name!,
            api.Reference(parameter.ParameterType, NullableMetadata.Create(parameter), TupleNames(parameter)), api.Tag(method, "param", parameter.Name)));
        var tests = requirements.Where(item => owner.HasAttribute<ManagerAttribute>() && item.Manager == owner && item.Operation == method.Name)
            .Select(item => new BusinessRequirement(api.Node(item.Test)));
        return new(node with { Name = name }, [.. parameters], api.Reference(result, info, TupleNames(method.ReturnParameter)),
            api.Tag(method, "returns"), [.. tests], RaisedEvents(method));
    }

    private ImmutableArray<string> RaisedEvents(MethodInfo method)
    {
        return [.. method.CustomAttributes
            .Where(attribute => attribute.AttributeType.IsGenericType
                && attribute.AttributeType.GetGenericTypeDefinition().IsType("ControlBatyr.RaisesAttribute`1"))
            .Select(attribute =>
            {
                var publisher = attribute.AttributeType.GetGenericArguments()[0];
                var recordManagers = EventManagers(publisher).ToArray();
                if (attribute.ConstructorArguments.Count == 0)
                {
                    if (recordManagers.Length != 1 || domains.Count(domain => domain.RecordEvents.Contains(publisher)) != 1)
                    {
                        throw new InvalidOperationException($"Operation {method.DeclaringType?.FullName}.{method.Name} raises {publisher.Name}, which must be an [Event<TManager>] type of exactly one domain in the supplied assemblies; an [EventPublisher<TManager>] requires an event name.");
                    }
                    return Id(publisher);
                }
                if (recordManagers.Length > 0)
                {
                    throw new InvalidOperationException($"Operation {method.DeclaringType?.FullName}.{method.Name} raises record event {publisher.Name}, which must be used without an event name.");
                }
                var name = (string?)attribute.ConstructorArguments[0].Value;
                if (name is null)
                {
                    throw new InvalidOperationException($"Operation {method.DeclaringType?.FullName}.{method.Name} raises {publisher.Name}, which requires an event name.");
                }
                var item = publisher.GetEvent(name);
                if (!suppliedPublishers.Contains(publisher) || item?.AddMethod?.IsStatic != false
                    || domains.Count(domain => domain.Publishers.Contains(publisher)) != 1)
                {
                    throw new InvalidOperationException($"Operation {method.DeclaringType?.FullName}.{method.Name} raises {publisher.Name}.{name}, which must be a public instance event on an [EventPublisher<TManager>] with one publisher domain in the supplied assemblies.");
                }
                return Id(item);
            }).Distinct()];
    }

    private static IEnumerable<Type> EventManagers(Type type) => type.CustomAttributes
        .Where(attribute => attribute.AttributeType.IsGenericType
            && attribute.AttributeType.GetGenericTypeDefinition().IsType("ControlBatyr.EventAttribute`1"))
        .Select(attribute => attribute.AttributeType.GetGenericArguments()[0]);

    private static EventInfo[] EventsOf(Type type)
    {
        return type.GetEvents(PublicMembers).OrderBy(item => item.MetadataToken).ToArray();
    }
    private static ParameterInfo[] EventParameters(EventInfo item)
    {
        return item.EventHandlerType!.GetMethod("Invoke")!.GetParameters();
    }

    private ImmutableArray<TypeReference> Payloads(EventInfo item)
    {
        var handler = item.EventHandlerType!;
        var definition = handler.IsGenericType ? handler.GetGenericTypeDefinition() : handler;
        var declared = definition.GetMethod("Invoke")!.GetParameters();
        var handlerInfo = NullableMetadata.Create(item);
        return [.. EventParameters(item).Select((parameter, index) =>
        {
            // Delegate annotations describe T?, while the event's arguments describe the actual payload.
            var declaredType = declared[index].ParameterType;
            var info = declaredType.IsGenericParameter
                ? handlerInfo.GenericTypeArguments.ElementAtOrDefault(declaredType.GenericParameterPosition)
                : NullableMetadata.Create(parameter);
            return api.Reference(parameter.ParameterType, info);
        })];
    }

    private static bool Excluded(Type type)
    {
        return type.HasAttribute<PersistenceAttribute>();
    }
    private void Discover(Type type)
    {
        if (type.HasElementType)
        {
            Discover(type.GetElementType()!);
            return;
        }
        if (type.IsType("System.Void") || type.IsType("System.Threading.CancellationToken") || type.IsType("System.Threading.Tasks.Task") || type.IsType("System.Threading.Tasks.ValueTask")
            || type.IsGenericParameter || Excluded(type))
        {
            return;
        }
        if (type.IsGenericType)
        {
            foreach (var argument in type.GetGenericArguments())
            {
                Discover(argument);
            }
            if (Framework(type))
            {
                return;
            }
            type = type.GetGenericTypeDefinition();
        }
        if (Framework(type) || !models.Add(type) || type.IsEnum)
        {
            return;
        }
        foreach (var member in DataOf(type))
        {
            Discover(MemberType(member));
        }
        DiscoverMethods(type);
    }

    private void DiscoverMethods(Type type)
    {
        foreach (var method in MethodsOf(type))
        {
            Discover(ReturnType(method.ReturnType));
            foreach (var parameter in ParametersOf(method))
            {
                Discover(parameter.ParameterType);
            }
        }
    }

    internal static IEnumerable<MethodInfo> MethodsOf(Type type)
    {
        var equalityTypes = type.GetInterfaces()
            .Where(item => item.IsGenericType && item.GetGenericTypeDefinition().IsType("System.IEquatable`1"))
            .Select(item => item.GetGenericArguments()[0]).ToHashSet();
        return type.GetMethods(PublicMembers)
            .Where(method => !method.IsSpecialName && !ObjectMethod(method)
                && !(method.Name == "Equals" && !method.IsStatic && !method.IsGenericMethod
                    && method.ReturnType.IsType("System.Boolean") && method.GetParameters() is [var parameter]
                    && equalityTypes.Contains(parameter.ParameterType))
                && !method.HasAttribute<CompilerGeneratedAttribute>())
            .OrderBy(method => method.MetadataToken);
    }

    private static bool ObjectMethod(MethodInfo method)
    {
        if (method.DeclaringType.IsType("System.Object")) return true;
        if (!method.IsVirtual || (method.Attributes & MethodAttributes.NewSlot) != 0) return false;
        var parameters = method.GetParameters().Select(parameter => parameter.ParameterType).ToArray();
        for (var parent = method.DeclaringType?.BaseType; parent is not null; parent = parent.BaseType)
        {
            var overridden = parent.GetMethods(PublicMembers | BindingFlags.DeclaredOnly)
                .FirstOrDefault(candidate => candidate.IsVirtual && candidate.Name == method.Name
                    && candidate.GetGenericArguments().Length == method.GetGenericArguments().Length
                    && candidate.GetParameters().Select(parameter => parameter.ParameterType).SequenceEqual(parameters));
            if (overridden is not null) return ObjectMethod(overridden);
        }
        return false;
    }

    private static ParameterInfo[] ParametersOf(MethodInfo method)
    {
        return method.GetParameters()
            .Where(parameter => !parameter.ParameterType.IsType("System.Threading.CancellationToken")).ToArray();
    }

    private static Type ReturnType(Type type)
    {
        return type.IsType("System.Threading.Tasks.Task") || type.IsType("System.Threading.Tasks.ValueTask") ? type.Assembly.GetType("System.Void", throwOnError: true)!
            : type.IsGenericType && (type.GetGenericTypeDefinition().IsType("System.Threading.Tasks.Task`1") || type.GetGenericTypeDefinition().IsType("System.Threading.Tasks.ValueTask`1"))
                ? type.GetGenericArguments()[0] : type;
    }

}
