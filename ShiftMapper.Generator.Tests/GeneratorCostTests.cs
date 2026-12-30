using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using ShiftMapper.Generator.Tests.Infrastructure;
using Xunit;

namespace ShiftMapper.Generator.Tests;

/// <summary>
/// What the generator itself COSTS at build time, as the project around it grows.
///
/// <para>Nothing here measures seconds: those depend on the machine. The measure is the number of
/// bytes the generator allocates on its own thread, which is nearly the same on every run and grows
/// with the work. A project twice as large may cost twice as much; it may not cost four times as
/// much.</para>
///
/// <para>Alone, not beside other tests: compilations share what they load from the references, so a
/// generator running on another thread at the same time moves work into or out of a measurement.</para>
/// </summary>
[CollectionDefinition(nameof(GeneratorCostTests), DisableParallelization = true)]
[Collection(nameof(GeneratorCostTests))]
public class GeneratorCostTests
{
    /// <summary>The shape of an EF Core migration: one method, one large lambda per table.</summary>
    private static string Migration(int tables)
    {
        var sb = new StringBuilder(
            """
            using System;

            public class ColumnBuilder { public ColumnBuilder HasColumnType(string type) => this; }

            public class TableBuilder
            {
                public ColumnBuilder Property<T>(string name) => new();
                public void HasKey(params string[] names) { }
                public void HasKey<T>(Func<Row, T> key) { }
                public void OwnsOne(string name, Action<TableBuilder> build) { }
            }

            public class Row { public int Id { get; set; } }

            public class ModelBuilder { public void Entity(string name, Action<TableBuilder> build) { } }

            public class Migration
            {
                public void BuildModel(ModelBuilder modelBuilder)
                {

            """);

        for (int table = 0; table < tables; table++)
        {
            sb.AppendLine($"modelBuilder.Entity(\"Table{table}\", b => {{");

            for (int column = 0; column < 10; column++)
                sb.AppendLine($"b.Property<int>(\"Column{column}\").HasColumnType(\"int\");");

            sb.AppendLine("b.OwnsOne(\"Owned\", b1 => { b1.Property<string>(\"Name\").HasColumnType(\"text\"); b1.HasKey(\"Name\"); });");
            sb.AppendLine("b.HasKey(\"Column0\"); b.HasKey(x => x.Id); b.HasKey(x => new { x.Id, Other = x.Id }); });");
        }

        return sb.AppendLine("} }").ToString();
    }

    /// <summary>A mapper class with this many maps, each with a customized member and a nested child.</summary>
    private static string Maps(int maps)
    {
        var types = new StringBuilder("using ShiftMapper;\n");
        var mapper = new StringBuilder("public class BigMapper : ShiftMapperBase { public BigMapper() {\n");

        for (int map = 0; map < maps; map++)
        {
            types.AppendLine($"public class Child{map} {{ public int Id {{ get; set; }} public string Name {{ get; set; }} = \"\"; }}");
            types.AppendLine($"public class ChildDto{map} {{ public int Id {{ get; set; }} public string Name {{ get; set; }} = \"\"; }}");
            types.AppendLine($"public class Entity{map} {{ public int Id {{ get; set; }} public string A {{ get; set; }} = \"\"; public string B {{ get; set; }} = \"\"; public Child{map} Child {{ get; set; }} = new(); }}");
            types.AppendLine($"public class Dto{map} {{ public long Id {{ get; set; }} public string A {{ get; set; }} = \"\"; public string C {{ get; set; }} = \"\"; public ChildDto{map} Child {{ get; set; }} = new(); }}");
            mapper.AppendLine($"CreateMap<Child{map}, ChildDto{map}>();");
            mapper.AppendLine($"CreateMap<Entity{map}, Dto{map}>().ForMember(d => d.C, opt => opt.MapFrom(e => e.B));");
        }

        return types.Append(mapper).AppendLine("} }").ToString();
    }

    private const string OneMap =
        """
        using ShiftMapper;
        public class Source { public int Id { get; set; } }
        public class Destination { public int Id { get; set; } }
        public class SmallMapper : ShiftMapperBase { public SmallMapper() => CreateMap<Source, Destination>(); }
        """;

    private static CSharpCompilation Compile(string name, ImmutableArray<MetadataReference> extra, params string[] sources) =>
        CSharpCompilation.Create(
            name,
            sources.Select((source, index) => CSharpSyntaxTree.ParseText(source, path: $"File{index}.cs")),
            GeneratorHarness.MetadataReferences.AddRange(extra),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable, concurrentBuild: false));

    /// <summary>The bytes one run of the generator allocates, on a compilation nothing has read yet.</summary>
    private static long Generate(CSharpCompilation compilation, out Compilation updated)
    {
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new ShiftMapperGenerator());

        long before = GC.GetAllocatedBytesForCurrentThread();
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out updated, out _);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.All(driver.GetRunResult().Results, result => Assert.Null(result.Exception));

        return bytes;
    }

    /// <summary>
    /// A package whose maps each customize fifteen members: one attribute for every map, and one for every
    /// member. Written without method bodies, because a consumer reads the attributes alone.
    /// </summary>
    private static MetadataReference Package(int maps)
    {
        var types = new StringBuilder("using ShiftMapper;\n");
        var mapper = new StringBuilder("public class PackageMapper : ShiftMapperBase { public PackageMapper() {\n");

        for (int map = 0; map < maps; map++)
        {
            types.AppendLine($"public class Entity{map} {{ public int Id {{ get; set; }} }}");
            types.AppendLine($"public class Dto{map} {{");
            mapper.Append($"CreateMap<Entity{map}, Dto{map}>()");

            for (int member = 0; member < 15; member++)
            {
                types.AppendLine($"public int Member{member} {{ get; set; }}");
                mapper.AppendLine($".ForMember(d => d.Member{member}, opt => opt.MapFrom(e => e.Id))");
            }

            types.AppendLine("}");
            mapper.AppendLine(";");
        }

        Generate(Compile("Package", [], types.Append(mapper).AppendLine("} }").ToString()), out Compilation package);

        using var stream = new MemoryStream();
        Assert.True(package.Emit(stream, options: new EmitOptions(metadataOnly: true)).Success);
        stream.Position = 0;

        return MetadataReference.CreateFromStream(stream);
    }

    /// <summary>
    /// Twice the input may cost about twice as much. Work that grows with the square of the input costs
    /// up to four times as much, and 2.3 is far enough from both.
    /// </summary>
    private static void GrowsInStep(long once, long twice) =>
        Assert.True(
            twice < once * 2.3,
            $"Twice the input cost {(double)twice / once:F2} times as much ({once:N0} bytes, then {twice:N0}).");

    /// <summary>
    /// A lambda that never mentions a member of a configuration surface is not one, and its text says so.
    /// Asking for its parameter's type instead binds the whole method around it: in a project with a few
    /// hundred EF Core migrations that was over 90% of the generator's time.
    /// </summary>
    [Fact]
    public void A_migration_is_never_bound()
    {
        Generate(Compile("Warm", [], OneMap, Migration(2)), out _);

        long small = Generate(Compile("App", [], OneMap, Migration(50)), out _);
        long large = Generate(Compile("App", [], OneMap, Migration(100)), out _);

        // About 15,000 bytes for each table is the compiler walking the file; binding it takes ten times that.
        Assert.True(large - small < 50 * 60_000, $"Each table of a migration cost {(large - small) / 50:N0} bytes.");
    }

    [Fact]
    public void The_cost_of_a_projects_own_maps_grows_in_step_with_their_number()
    {
        Generate(Compile("Warm", [], Maps(2)), out _);

        GrowsInStep(
            Generate(Compile("App", [], Maps(25)), out _),
            Generate(Compile("App", [], Maps(50)), out _));
    }

    /// <summary>A package's maps come back from attributes, which is a different reader with a cost of its own.</summary>
    [Fact]
    public void The_cost_of_a_packages_maps_grows_in_step_with_their_number()
    {
        Generate(Compile("Warm", [Package(2)], OneMap), out _);

        GrowsInStep(
            Generate(Compile("App", [Package(30)], OneMap), out _),
            Generate(Compile("App", [Package(60)], OneMap), out _));
    }
}
