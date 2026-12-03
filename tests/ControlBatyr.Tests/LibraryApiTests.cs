using System.Reflection;
using System.Runtime.InteropServices;
using ControlBatyr.Inspection;
using ControlBatyr.Requirements;
using Xunit;

namespace ControlBatyr.Tests;

public sealed class LibraryApiTests
{
    [Fact]
    public void Public_types_expose_their_declared_constructors_methods_and_properties()
    {
        var model = Read();
        var scope = model.Domains.Single(domain => domain.Name == nameof(Scope));

        Assert.Collection(scope.Operations,
            constructor =>
            {
                Assert.EndsWith("|M:ControlBatyr.Tests.Scope.#ctor(System.String)", constructor.Node.Id);
                Assert.Equal("Creates a named scope.", constructor.Node.Summary);
            },
            generic =>
            {
                Assert.Equal("GetAsync&lt;T&gt;", generic.Node.Name);
                Assert.Equal("Task", generic.ReturnType.Name);
                Assert.Equal("?", Assert.Single(generic.ReturnType.Arguments).Suffix);
                Assert.Equal("CancellationToken", Assert.Single(generic.Parameters).Type.Name);
            },
            overload => Assert.Equal("GetAsync", overload.Node.Name),
            property => Assert.EndsWith("|P:ControlBatyr.Tests.Scope.Name", property.Node.Id),
            indexer =>
            {
                Assert.EndsWith("|P:ControlBatyr.Tests.Scope.Item(System.Int32)", indexer.Node.Id);
                Assert.Equal("index", Assert.Single(indexer.Parameters).Name);
            });
        Assert.Contains(model.Domains, domain => domain.Name == nameof(IScope));
        Assert.Contains(model.Domains, domain => domain.Name == nameof(ScopeFactory));
        Assert.DoesNotContain(model.Domains, domain => domain.Name == nameof(InternalScope));
        Assert.DoesNotContain(model.Domains, domain => domain.Name == nameof(InternalScope.Nested));
    }

    [Fact]
    public void Requirements_are_attached_to_every_overload_of_the_named_member()
    {
        var model = Read();
        var scope = model.Domains.Single(domain => domain.Name == nameof(Scope));
        var overloads = scope.Operations.Where(operation => operation.Node.Name.StartsWith(nameof(Scope.GetAsync), StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, overloads.Length);
        Assert.All(overloads, operation =>
        {
            var requirement = Assert.Single(operation.Requirements).Node;
            Assert.Equal(nameof(Case_fact_is_computed_once_per_case), requirement.Name);
            Assert.Equal("D8. A fact declared per case is computed once and reused by every turn of the case.", requirement.Summary);
            Assert.EndsWith("LibraryApiTests.cs", requirement.SourceFile);
        });
        Assert.All(scope.Operations.Except(overloads), operation => Assert.Empty(operation.Requirements));

        var reference = new MarkdownRenderer(model, library: true).Render().Single(page => page.RelativePath == "scope.reference.md").Markdown;
        Assert.Contains("#### GetAsync&lt;T&gt;", reference);
        Assert.Contains("**Requirements**\n\n- D8. A fact declared per case", reference);
    }

    [Fact]
    public void Signature_models_are_linked_and_unused_models_appear_in_the_index()
    {
        var model = Read();
        var operation = model.Domains.Single(domain => domain.Name == nameof(ScopeFactory)).Operations.Single();
        var record = model.Models.Single(item => item.Node.Name == nameof(ScopeReading));
        Assert.True(record.IsRecord);
        Assert.Equal(record.Node.Id, operation.ReturnType.ModelId);
        Assert.Contains(model.Models, item => item.Node.Name == "ScopeSize&lt;T&gt;");
        Assert.Contains(model.Models, item => item.Node.Name == nameof(ScopeUnit) && item.IsEnum);
        Assert.DoesNotContain(model.Models, item => item.Node.Name == nameof(InternalSize));

        var pages = new MarkdownRenderer(model, library: true).Render();
        Assert.Contains("[ScopeReading](scopefactory.reference.md#type-controlbatyr-tests-scopereading)",
            pages.Single(page => page.RelativePath == "scopefactory.md").Markdown);
        Assert.Contains("[ScopeUnit](shared.md#type-controlbatyr-tests-scopeunit)",
            pages.Single(page => page.RelativePath == "index.md").Markdown);
    }

    [Fact]
    public void Code_spans_keep_literal_characters_and_table_pipes_stay_in_the_cell()
    {
        var reference = new MarkdownRenderer(Read(), library: true).Render()
            .Single(page => page.RelativePath == "scope.reference.md").Markdown;

        Assert.Contains("Outside &lt;tag&gt; &amp; inside `Get<T>(a & b | c)` and `` `Get<T>()` ``.", reference);
        Assert.Contains("| name | string | A name like `a\\|b<T> & c`. |", reference);
    }

    [Fact]
    public void Generic_domain_names_distinguish_types_with_the_same_name()
    {
        var pages = new MarkdownRenderer(Read(), library: true).Render();
        var index = pages.Single(page => page.RelativePath == "index.md").Markdown;

        Assert.Contains("- [IScope](iscope-", index);
        Assert.Contains("- [IScope&lt;T&gt;](iscope-", index);
        Assert.Contains(pages, page => page.Markdown.StartsWith("# IScope&lt;T&gt; reference\n", StringComparison.Ordinal));
    }

    [Fact]
    public void Marker_types_have_pages_and_summaries()
    {
        var pages = new MarkdownRenderer(Read(), library: true).Render();
        var index = pages.Single(page => page.RelativePath == "index.md").Markdown;

        Assert.Contains("- [IScopeMarker](iscopemarker.md) — Marks a scope.", index);
        Assert.Contains("- [ScopeMarker](scopemarker.md) — Groups scope markers.", index);
        Assert.Contains("Marks a scope.", pages.Single(page => page.RelativePath == "iscopemarker.reference.md").Markdown);
    }

    /// <summary>A scope size exposes its supplied value.</summary>
    [Fact]
    [Requirement<ScopeSize<int>>(nameof(ScopeSize<int>.Value))]
    public void Model_property_requirements_appear_with_the_data()
    {
        Assert.Equal(3, new ScopeSize<int>(3).Value);

        var model = Read();
        var markdown = new MarkdownRenderer(model, library: true).Render()
            .Single(page => page.RelativePath == "scopefactory.reference.md").Markdown;
        Assert.Contains("**Requirements for `Value`**\n\n- A scope size exposes its supplied value. — [Source]", markdown);
        var json = Assert.Single(Assert.Single(Outputs.Select("model", library: true)).Render(model)).Content;
        Assert.Contains(".Model_property_requirements_appear_with_the_data", json);
    }

    [Fact]
    public void A_missing_target_fails_even_if_the_same_test_has_a_documented_target()
    {
        var error = Assert.Throws<InvalidOperationException>(() => Read(typeof(BrokenRequirement)));

        Assert.Contains("BrokenRequirement.Example", error.Message);
        Assert.Contains("ControlBatyr.Tests.Scope.Missing", error.Message);
        Assert.DoesNotContain("ControlBatyr.Tests.Scope.Name", error.Message);
    }

    private sealed class BrokenRequirement
    {
        [Requirement<Scope>(nameof(Scope.Name))]
        [Requirement<Scope>("Missing")]
        public void Example() { }
    }

    /// <summary>D8. A fact declared per case is computed once and reused by every turn of the case.</summary>
    [Fact]
    [Requirement<Scope>(nameof(Scope.GetAsync))]
    public async Task Case_fact_is_computed_once_per_case()
    {
        var scope = new Scope("example");
        var cancellationToken = TestContext.Current.CancellationToken;
        Assert.Same(await scope.GetAsync<string>(cancellationToken), await scope.GetAsync<string>(cancellationToken));
        Assert.Equal(1, scope.Reads);
    }

    private static BusinessApiModel Read(Type? requirementType = null)
    {
        var paths = Directory.GetFiles(AppContext.BaseDirectory, "*.dll")
            .Concat(Directory.GetFiles(RuntimeEnvironment.GetRuntimeDirectory(), "*.dll"));
        using var context = new MetadataLoadContext(new PathAssemblyResolver(paths), "System.Runtime");
        var assembly = context.LoadFromAssemblyPath(typeof(Scope).Assembly.Location);
        var requirements = assembly.GetType((requirementType ?? typeof(LibraryApiTests)).FullName!, throwOnError: true)!;
        return new LibraryApiReader(AppContext.BaseDirectory, [requirements]).Read([assembly]);
    }
}

public sealed class Scope : IScope
{
    private string? fact;

    /// <summary>Creates a named scope.</summary>
    /// <param name="name">A name like `a|b&lt;T&gt; &amp; c`.</param>
    public Scope(string name) => Name = name;

    public Task<T?> GetAsync<T>(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult((T?)(object)(fact ??= Compute()));
    }

    public Task<string> GetAsync(string key) => Task.FromResult(key);

    /// <summary>Outside &lt;tag&gt; &amp; inside `Get&lt;T&gt;(a &amp; b | c)` and `` `Get&lt;T&gt;()` ``.</summary>
    public string Name { get; }

    public char this[int index] => Name[index];

    internal int Reads { get; private set; }

    private string Compute()
    {
        Reads++;
        return Name;
    }
}

public interface IScope
{
    string Name { get; }
}

public interface IScope<T>
{
    T Value { get; }
}

/// <summary>Marks a scope.</summary>
public interface IScopeMarker;

/// <summary>Groups scope markers.</summary>
public static class ScopeMarker;

public static class ScopeFactory
{
    public static ScopeReading Read() => new(new ScopeSize<int>(1));
}

public sealed record ScopeReading(ScopeSize<int> Size);

public readonly record struct ScopeSize<T>(T Value);

public enum ScopeUnit { Item }

internal sealed class InternalScope
{
    public string Name => "";

    public sealed class Nested;
}

internal readonly record struct InternalSize(int Value);
