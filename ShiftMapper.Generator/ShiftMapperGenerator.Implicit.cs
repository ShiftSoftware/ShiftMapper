using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ShiftMapper.Generator;

/// <summary>
/// IMPLICIT MAPS — maps declared by a FRAMEWORK's generic type rather than by a <c>CreateMap</c>.
///
/// <para><b>The problem they solve.</b> A framework whose base class is closed once per entity —
/// <c>Repository&lt;TEntity, TList, TView&gt;</c> — knows which pairs every application maps, and the
/// application's author should not have to write those pairs down a second time. But a generator
/// cannot read another generator's output, so the framework cannot write the <c>CreateMap</c>s for
/// the application; and it cannot ask the application to. So the framework marks its base type
/// with <see cref="ShiftMapperDeclaresMapAttribute"/> — once, in its own package — and THIS generator,
/// compiling the application, reads the marker off the base type's metadata, substitutes the
/// closing type's arguments, and declares the maps as if a mapper class had.</para>
///
/// <para><b>Three things follow.</b> An implicit map is the LOWEST priority declaration of its pair:
/// a <c>CreateMap</c> anywhere in the project replaces it, silently but not invisibly (SM0047,
/// informational), which is the whole customization story. It NESTS: the marker's <c>Nested</c>
/// depth declares implicit maps for the class-typed members below it, so a DTO graph maps with
/// nothing written. And it can be CONFIGURED where the framework's user configures everything else:
/// a lambda over a <see cref="ShiftMapperConfigurationSurface"/> is read here for its shape, exactly as
/// a mapper class's constructor is, and baked into the implicit maps of the type it is written in.</para>
///
/// <para>All of it is generated into one <c>ImplicitMapper</c> class per assembly — a real, empty,
/// public <c>ShiftMapperBase</c> — so the maps travel to referencing projects through the same
/// metadata every package mapper uses, and are constructed at run time by the same code.</para>
/// </summary>
public sealed partial class ShiftMapperGenerator
{
    private const string DeclaresMapAttributeMetadataName = "ShiftMapper.ShiftMapperDeclaresMapAttribute";

    private const string SurfaceBaseMetadataName = "ShiftMapper.ShiftMapperConfigurationSurface";

    /// <summary>The name of the generated class implicit maps are declared by, in the generated namespace.</summary>
    private const string ImplicitMapperClassName = "ImplicitMapper";

    /// <summary>The fully qualified name of this compilation's implicit mapper class.</summary>
    private static string ImplicitMapperNameOf(Compilation compilation) =>
        $"global::{GeneratedNamespaceOf(compilation)}.{ImplicitMapperClassName}";

    /// <summary>One pair a marker declared for one closing type — where it was closed, and how.</summary>
    internal sealed class ImplicitSource
    {
        public ImplicitSource(
            INamedTypeSymbol closingType,
            INamedTypeSymbol source,
            INamedTypeSymbol destination,
            LocationInfo? location,
            int nested,
            bool? flattening,
            INamedTypeSymbol? rules,
            bool isReverse = false)
        {
            ClosingType = closingType;
            Source = source;
            Destination = destination;
            Location = location;
            Nested = nested;
            Flattening = flattening;
            Rules = rules;
            IsReverse = isReverse;
        }

        /// <summary>
        /// The opposite direction of a marker with <c>Reverse = true</c> — analysed as a reverse map,
        /// so a destination member the reverse cannot fill is a note (SM0006) rather than a warning,
        /// exactly as it is for <c>.ReverseMap()</c>. Nested maps below it are reverse too.
        /// </summary>
        public bool IsReverse { get; }

        /// <summary>The repository, entity or whatever closed the marked type: where diagnostics land.</summary>
        public INamedTypeSymbol ClosingType { get; }

        public INamedTypeSymbol Source { get; }

        public INamedTypeSymbol Destination { get; }

        public LocationInfo? Location { get; }

        public int Nested { get; }

        public bool? Flattening { get; }

        public INamedTypeSymbol? Rules { get; }

        public string Key => FullName(Source) + "->" + FullName(Destination);
    }

    /// <summary>What one <c>Mapping(m =&gt; …)</c> lambda said about one pair.</summary>
    internal sealed class SurfaceEntry
    {
        public SurfaceEntry(Refinements refinements, INamedTypeSymbol configurator, LocationInfo? location)
        {
            Refinements = refinements;
            Configurator = configurator;
            Location = location;
        }

        public Refinements Refinements { get; }

        /// <summary>The type the lambda is written in — the one that holds the expressions at run time.</summary>
        public INamedTypeSymbol Configurator { get; }

        public LocationInfo? Location { get; }
    }

    /// <summary>Everything the configuration surfaces of one compilation said, by pair and by configurator.</summary>
    internal sealed class SurfaceConfigurations
    {
        private readonly Dictionary<string, SurfaceEntry> _byPair = new(StringComparer.Ordinal);

        /// <summary>The nesting depth a configurator asked for with <c>m.Nested(n)</c>, by configurator name.</summary>
        public Dictionary<string, int> NestedByConfigurator { get; } = new(StringComparer.Ordinal);

        /// <summary>Problems found while reading — SM0035 positions, SM0050 clashes — with locations.</summary>
        public List<PositionedProblem> Problems { get; } = new();

        public int Count => _byPair.Count;

        public IEnumerable<string> Pairs => _byPair.Keys;

        internal void Add(string pairKey, SurfaceEntry entry, string sourceName, string destinationName)
        {
            if (_byPair.TryGetValue(pairKey, out SurfaceEntry? existing))
            {
                // The SAME configurator again: another `m.View.ForMember(...)` statement of the same lambda,
                // or the same lambda read twice (a partial type, two files). One configuration, merged —
                // member by member, so a statement per member reads as naturally as one chain.
                if (SymbolEqualityComparer.Default.Equals(existing.Configurator, entry.Configurator))
                {
                    _byPair[pairKey] = new SurfaceEntry(Merge(existing.Refinements, entry.Refinements), existing.Configurator, existing.Location);
                    return;
                }

                Problems.Add(new PositionedProblem(
                    $"SM0050|'{sourceName}' to '{destinationName}' is configured by both " +
                    $"'{existing.Configurator.Name}' and '{entry.Configurator.Name}'. The map is one map, so " +
                    "which configuration applied would depend on construction order. Configure the pair in " +
                    "one of them, move the configuration to a mapper class, or give one of them its own DTO.",
                    entry.Location));

                return;
            }

            _byPair[pairKey] = entry;
        }

        internal bool TryGet(string pairKey, out SurfaceEntry entry) => _byPair.TryGetValue(pairKey, out entry!);

        /// <summary>Two readings of one pair's configuration as one: the members of both, each once; a flag set by either.</summary>
        private static Refinements Merge(Refinements first, Refinements second)
        {
            var customized = first.Customized.ToList();

            foreach (CustomProperty custom in second.Customized)
            {
                if (!customized.Any(known => known.Name == custom.Name))
                    customized.Add(custom);
            }

            var unconvertible = first.Unconvertible.ToList();

            foreach (UnmappedProperty unmapped in second.Unconvertible)
            {
                if (!unconvertible.Any(known => known.PropertyName == unmapped.PropertyName))
                    unconvertible.Add(unmapped);
            }

            return new Refinements(
                first.Ignored.Union(second.Ignored).ToImmutableArray(),
                customized.ToImmutableArray(),
                unconvertible.ToImmutableArray(),
                first.Conditioned.Union(second.Conditioned).ToImmutableArray(),
                first.ConstructsWithFactory || second.ConstructsWithFactory,
                first.ConvertsWithExpression || second.ConvertsWithExpression,
                first.HasBeforeMap || second.HasBeforeMap,
                first.HasAfterMap || second.HasAfterMap,
                first.HasAllMembersCondition || second.HasAllMembersCondition,
                first.IncludedBases.Union(second.IncludedBases).ToImmutableArray(),
                first.IncludedDerived.Length > 0 ? first.IncludedDerived : second.IncludedDerived,
                first.AsConcrete ?? second.AsConcrete,
                first.AsConcreteRejected ?? second.AsConcreteRejected);
        }
    }

    // ---------------------------------------------------------------------
    // READING THE MARKERS
    // ---------------------------------------------------------------------

    /// <summary>
    /// Every implicit map the local types declare by closing a marked generic type — through their
    /// base chain, or through an attribute whose class is marked. Deduplicated by pair: two closing
    /// types over one pair (two repositories, a repository and an endpoint) declare it once, with
    /// the deepest nesting either asked for.
    /// </summary>
    internal static List<ImplicitSource> ReadImplicitSources(
        Compilation compilation,
        List<PositionedProblem> problems,
        CancellationToken cancellationToken)
    {
        var sources = new List<ImplicitSource>();

        INamedTypeSymbol? marker = compilation.GetTypeByMetadataName(DeclaresMapAttributeMetadataName);

        if (marker is null)
            return sources;

        var byKey = new Dictionary<string, int>(StringComparer.Ordinal);

        void Offer(ImplicitSource source)
        {
            if (byKey.TryGetValue(source.Key, out int index))
            {
                ImplicitSource kept = sources[index];

                if (source.Nested > kept.Nested)
                {
                    sources[index] = new ImplicitSource(
                        kept.ClosingType, kept.Source, kept.Destination, kept.Location,
                        source.Nested, kept.Flattening, kept.Rules, kept.IsReverse);
                }

                return;
            }

            byKey[source.Key] = sources.Count;
            sources.Add(source);
        }

        foreach (INamedTypeSymbol closing in LocalTypes(compilation.Assembly.GlobalNamespace, cancellationToken))
        {
            if (closing.TypeKind != TypeKind.Class || closing.IsAbstract)
                continue;

            LocationInfo? classLocation = closing.DeclaringSyntaxReferences.Length == 0
                ? null
                : LocationInfo.CreateFrom(
                    closing.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is ClassDeclarationSyntax declaration
                        ? (SyntaxNode)declaration.Identifier.Parent!
                        : closing.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken));

            // (a) The base chain: `class InvoiceRepository : Repository<DB, Invoice, InvoiceListDto, InvoiceDto>`.
            for (INamedTypeSymbol? baseType = closing.BaseType; baseType is not null; baseType = baseType.BaseType)
            {
                foreach (ImplicitSource source in Declared(
                             marker, baseType.OriginalDefinition, baseType.TypeArguments, closing, classLocation, problems))
                {
                    Offer(source);
                }
            }

            // (b) The attributes: `[Endpoint<InvoiceListDto, InvoiceDto>] class Invoice`.
            foreach (AttributeData attribute in closing.GetAttributes())
            {
                if (attribute.AttributeClass is not { } attributeClass)
                    continue;

                LocationInfo? attributeLocation =
                    attribute.ApplicationSyntaxReference?.GetSyntax(cancellationToken) is { } applied
                        ? LocationInfo.CreateFrom(applied)
                        : classLocation;

                foreach (ImplicitSource source in Declared(
                             marker, attributeClass.OriginalDefinition, attributeClass.TypeArguments, closing,
                             attributeLocation, problems))
                {
                    Offer(source);
                }
            }
        }

        return sources;
    }

    /// <summary>The maps one marked type declares when closed with the given arguments.</summary>
    private static IEnumerable<ImplicitSource> Declared(
        INamedTypeSymbol marker,
        INamedTypeSymbol marked,
        ImmutableArray<ITypeSymbol> typeArguments,
        INamedTypeSymbol closing,
        LocationInfo? location,
        List<PositionedProblem> problems)
    {
        foreach (AttributeData attribute in marked.GetAttributes())
        {
            if (!SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, marker)
                || attribute.ConstructorArguments.Length != 2
                || attribute.ConstructorArguments[0].Value is not string sourceName
                || attribute.ConstructorArguments[1].Value is not string destinationName)
            {
                continue;
            }

            // A closing type that is itself generic closes nothing: there is no concrete pair yet.
            if (closing.IsGenericType)
                break;

            INamedTypeSymbol? source = Resolve(sourceName, marked, typeArguments, closing);
            INamedTypeSymbol? destination = Resolve(destinationName, marked, typeArguments, closing);

            if (source is null || destination is null)
            {
                problems.Add(new PositionedProblem(
                    $"SM0053|'{marked.Name}' declares an implicit map from '{sourceName}' to '{destinationName}', " +
                    $"but on '{closing.Name}' that does not name a concrete type. The marker names a type " +
                    "parameter of the marked type, or \"this\" for the closing type.",
                    location));

                continue;
            }

            bool reverse = Named(attribute, "Reverse") is true;
            int nested = Named(attribute, "Nested") is int depth ? depth : 0;

            bool? flattening = Named(attribute, "Flattening") switch
            {
                1 => true,
                2 => false,
                _ => null,
            };

            var rules = Named(attribute, "Rules") as INamedTypeSymbol;

            yield return new ImplicitSource(closing, source, destination, location, nested, flattening, rules);

            if (reverse)
                yield return new ImplicitSource(closing, destination, source, location, nested, flattening, rules, isReverse: true);
        }

        static object? Named(AttributeData attribute, string name)
        {
            foreach (KeyValuePair<string, TypedConstant> argument in attribute.NamedArguments)
            {
                if (string.Equals(argument.Key, name, StringComparison.Ordinal))
                    return argument.Value.Value;
            }

            return null;
        }
    }

    /// <summary>
    /// The symbol a fully qualified display name (<c>global::Ns.Outer.Inner</c>) came from, or null — for the
    /// nested pairs a MapModel keeps as strings. A nested type is tried with each dot turned into the '+' its
    /// metadata name uses, innermost first; a generic or otherwise unnameable type stays null.
    /// </summary>
    private static INamedTypeSymbol? ResolveDisplayName(Compilation compilation, string displayName)
    {
        string name = displayName.StartsWith("global::", StringComparison.Ordinal) ? displayName.Substring(8) : displayName;

        if (name.IndexOf('<') >= 0)
            return null;

        if (compilation.GetTypeByMetadataName(name) is { } direct)
            return direct;

        for (int dot = name.LastIndexOf('.'); dot > 0; dot = name.LastIndexOf('.', dot - 1))
        {
            name = name.Substring(0, dot) + "+" + name.Substring(dot + 1);

            if (compilation.GetTypeByMetadataName(name) is { } nested)
                return nested;
        }

        return null;
    }

    /// <summary>A marker name resolved against the closing: a type parameter's argument, or the closing type itself.</summary>
    private static INamedTypeSymbol? Resolve(
        string name,
        INamedTypeSymbol marked,
        ImmutableArray<ITypeSymbol> typeArguments,
        INamedTypeSymbol closing)
    {
        if (string.Equals(name, "this", StringComparison.OrdinalIgnoreCase))
            return closing;

        for (int i = 0; i < marked.TypeParameters.Length && i < typeArguments.Length; i++)
        {
            if (marked.TypeParameters[i].Name == name)
            {
                return typeArguments[i] is INamedTypeSymbol { TypeKind: not TypeKind.Error } argument
                       && argument is not ITypeParameterSymbol
                    ? argument
                    : null;
            }
        }

        return null;
    }

    // ---------------------------------------------------------------------
    // READING THE CONFIGURATION SURFACES
    // ---------------------------------------------------------------------

    /// <summary>
    /// Every <c>Mapping(m =&gt; …)</c> lambda in the compilation — any lambda whose one parameter is a
    /// configuration surface — read for what it says about each pair, exactly as a mapper class's
    /// constructor is read: the chain hanging off each surface property whose type is a
    /// <c>MapExpression&lt;S, D&gt;</c> is the chain hanging off a <c>CreateMap&lt;S, D&gt;()</c>.
    /// </summary>
    internal static SurfaceConfigurations ReadSurfaces(Compilation compilation, CancellationToken cancellationToken)
    {
        var surfaces = new SurfaceConfigurations();

        INamedTypeSymbol? surfaceBase = compilation.GetTypeByMetadataName(SurfaceBaseMetadataName);
        INamedTypeSymbol? mapExpression = compilation.GetTypeByMetadataName(MapExpressionMetadataName);

        if (surfaceBase is null || mapExpression is null)
            return surfaces;

        INamedTypeSymbol? memberOptions = compilation.GetTypeByMetadataName(MemberOptionsMetadataName);
        INamedTypeSymbol? allMemberOptions = compilation.GetTypeByMetadataName(AllMemberOptionsMetadataName);
        INamedTypeSymbol? mapOptions = compilation.GetTypeByMetadataName(MapOptionsMetadataName);

        HashSet<string> names = SurfaceMemberNames(compilation, surfaceBase, mapExpression, cancellationToken);

        foreach (SyntaxTree tree in compilation.SyntaxTrees)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // The analyzer's compilation holds what this generator wrote. No configuration lambda is ever
            // written there, and its projections are among the largest expressions in the project.
            if (IsOwnOutput(tree) || !Mentions(tree.GetText(cancellationToken).ToString(), names))
                continue;

            SemanticModel? model = null;

            foreach ((LambdaExpressionSyntax lambda, ParameterSyntax parameter) in SurfaceCandidates(tree.GetRoot(cancellationToken), names, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();

                model ??= compilation.GetSemanticModel(tree);

                if (model.GetDeclaredSymbol(parameter, cancellationToken) is not IParameterSymbol { Type: INamedTypeSymbol surfaceType }
                    || !DerivesFrom(surfaceType, surfaceBase))
                {
                    continue;
                }

                if (lambda.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault() is not { } enclosing
                    || model.GetDeclaredSymbol(enclosing, cancellationToken) is not INamedTypeSymbol configurator)
                {
                    continue;
                }

                ReadSurface(
                    model, lambda, parameter.Identifier.ValueText, configurator, mapExpression, memberOptions,
                    allMemberOptions, mapOptions, surfaces, cancellationToken);
            }
        }

        return surfaces;
    }

    /// <summary>The one member of a surface that is read by its name alone: <c>m.Nested(n)</c>.</summary>
    private const string NestedMember = "Nested";

    /// <summary>
    /// The names a configuration lambda has to mention for <see cref="ReadSurface"/> to find anything in it:
    /// <c>Nested</c>, and every property that can be a <c>MapExpression</c> — declared as one, or declared on
    /// a surface, or in an extension block, as a type parameter, which may be closed over one.
    ///
    /// <para>Two things the old, slower search read are left out on purpose: a parameter of another type that
    /// SHADOWS the surface's (<c>m =&gt; … Lazy&lt;MapExpression&lt;…&gt;&gt; m … m.Value</c>), which configures
    /// nothing, and a name written with an invisible formatting character inside it.</para>
    /// </summary>
    private static HashSet<string> SurfaceMemberNames(
        Compilation compilation, INamedTypeSymbol surfaceBase, INamedTypeSymbol mapExpression, CancellationToken cancellationToken)
    {
        var names = new HashSet<string>(StringComparer.Ordinal) { NestedMember };

        AddFrom(compilation.Assembly);

        foreach (IAssemblySymbol assembly in AssembliesAboveTheRuntime(compilation, cancellationToken))
            AddFrom(assembly);

        return names;

        void AddFrom(IAssemblySymbol assembly)
        {
            foreach (INamedTypeSymbol type in LocalTypes(assembly.GlobalNamespace, cancellationToken))
            {
                foreach (ISymbol member in type.GetMembers())
                {
                    if (member is IPropertySymbol property
                        && (SymbolEqualityComparer.Default.Equals(property.Type.OriginalDefinition, mapExpression)
                            || (property.Type is ITypeParameterSymbol && (type.IsExtension || DerivesFrom(type, surfaceBase)))))
                    {
                        names.Add(property.Name);
                    }
                }
            }
        }
    }

    /// <summary>
    /// The runtime and every referenced assembly that reaches it, directly or through others: a surface that
    /// derives from another package's surface need not mention the runtime itself.
    /// </summary>
    private static List<IAssemblySymbol> AssembliesAboveTheRuntime(Compilation compilation, CancellationToken cancellationToken)
    {
        var reached = new List<IAssemblySymbol>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { RuntimeAssemblyName };

        List<IAssemblySymbol> open = compilation.References
            .Select(compilation.GetAssemblyOrModuleSymbol)
            .OfType<IAssemblySymbol>()
            .ToList();

        // Rounds, because a reference may be listed before the one it reaches the runtime through.
        for (int before = -1; before != reached.Count;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            before = reached.Count;

            open.RemoveAll(assembly =>
            {
                if (assembly.Name != RuntimeAssemblyName
                    && !assembly.Modules.Any(module => module.ReferencedAssemblies.Any(referenced => names.Contains(referenced.Name))))
                {
                    return false;
                }

                names.Add(assembly.Name);
                reached.Add(assembly);

                return true;
            });
        }

        return reached;
    }

    /// <summary>
    /// Whether a file's text holds any of the names. A name can also be written with a unicode escape, so a
    /// file with one anywhere is taken as holding them.
    /// </summary>
    private static bool Mentions(string text, HashSet<string> names)
    {
        foreach (string name in names)
        {
            if (text.IndexOf(name, StringComparison.Ordinal) >= 0)
                return true;
        }

        return text.IndexOf("\\u", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// <summary>
    /// The lambdas of one file that <see cref="ReadSurface"/> could find anything in, in source order —
    /// answered from syntax alone, in one walk of the file.
    ///
    /// <para><b>Why it exists.</b> Asking for the TYPE of a lambda's parameter binds the whole statement
    /// around the lambda. A project with EF migrations has thousands of lambdas in very large methods, and
    /// asking each of them was over 90% of this generator's time there.</para>
    ///
    /// <para><b>Why it loses nothing.</b> <see cref="ReadSurface"/> acts on two shapes only: a one-argument
    /// call <c>m.Nested(n)</c>, and <c>m.List</c> read as a property that is a <c>MapExpression</c>. Such a
    /// property has one of the names given, and it cannot be called, so <c>m.Something(…)</c> is never the
    /// second shape. Keep the two in step: a shape read there and not listed here is a configuration lost
    /// in silence.</para>
    /// </summary>
    private static List<(LambdaExpressionSyntax Lambda, ParameterSyntax Parameter)> SurfaceCandidates(
        SyntaxNode root, HashSet<string> names, CancellationToken cancellationToken)
    {
        var candidates = new List<(LambdaExpressionSyntax Lambda, ParameterSyntax Parameter)>();
        var found = new HashSet<LambdaExpressionSyntax>();

        foreach (SyntaxNode node in root.DescendantNodes())
        {
            if (node is not MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax identifier } access
                || !names.Contains(access.Name.Identifier.ValueText))
            {
                continue;
            }

            if (access.Parent is InvocationExpressionSyntax call
                && (access.Name.Identifier.ValueText != NestedMember || call.ArgumentList.Arguments.Count != 1))
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();

            // EVERY enclosing lambda whose parameter has that name, not the nearest alone: ReadSurface goes
            // by the name too, so a lambda inside another one that reuses the name is read for both.
            for (SyntaxNode? outer = access.Parent; outer is not null and not MemberDeclarationSyntax; outer = outer.Parent)
            {
                if (outer is LambdaExpressionSyntax lambda
                    && OnlyParameter(lambda) is { } parameter
                    && parameter.Identifier.ValueText == identifier.Identifier.ValueText
                    && lambda.Body.FullSpan.Contains(access.FullSpan)
                    && found.Add(lambda))
                {
                    candidates.Add((lambda, parameter));
                }
            }
        }

        // An outer lambda always starts before the ones inside it, so this is the order of a walk.
        candidates.Sort(static (a, b) => a.Lambda.SpanStart.CompareTo(b.Lambda.SpanStart));

        return candidates;
    }

    private static ParameterSyntax? OnlyParameter(LambdaExpressionSyntax lambda) => lambda switch
    {
        SimpleLambdaExpressionSyntax simple => simple.Parameter,
        ParenthesizedLambdaExpressionSyntax { ParameterList.Parameters.Count: 1 } parenthesized => parenthesized.ParameterList.Parameters[0],
        _ => null,
    };

    /// <summary>
    /// Whether this generator wrote the file: the compiler puts a generated file in a folder named after
    /// the generator's type, on disk and in memory alike.
    /// </summary>
    private static bool IsOwnOutput(SyntaxTree tree)
    {
        string path = tree.FilePath;
        int file = path.LastIndexOfAny(PathSeparators);

        if (file <= 0)
            return false;

        int folder = path.LastIndexOfAny(PathSeparators, file - 1) + 1;

        return string.CompareOrdinal(path, folder, OwnOutputFolder, 0, OwnOutputFolder.Length) == 0
            && file - folder == OwnOutputFolder.Length;
    }

    private static readonly char[] PathSeparators = ['/', '\\'];

    private static readonly string OwnOutputFolder = typeof(ShiftMapperGenerator).FullName;

    private static void ReadSurface(
        SemanticModel model,
        LambdaExpressionSyntax lambda,
        string parameterName,
        INamedTypeSymbol configurator,
        INamedTypeSymbol mapExpression,
        INamedTypeSymbol? memberOptions,
        INamedTypeSymbol? allMemberOptions,
        INamedTypeSymbol? mapOptions,
        SurfaceConfigurations surfaces,
        CancellationToken cancellationToken)
    {
        string configuratorName = FullName(configurator);

        foreach (MemberAccessExpressionSyntax access in lambda.Body.DescendantNodesAndSelf().OfType<MemberAccessExpressionSyntax>())
        {
            if (access.Expression is not IdentifierNameSyntax identifier
                || identifier.Identifier.ValueText != parameterName)
            {
                continue;
            }

            // m.Nested(n) — the per-type depth. A constant, because it is baked.
            if (access.Name.Identifier.ValueText == NestedMember
                && access.Parent is InvocationExpressionSyntax nestedCall
                && nestedCall.ArgumentList.Arguments.Count == 1)
            {
                if (DescribeUnbakeablePosition(access, stopAt: lambda) is { } nestedPosition)
                {
                    surfaces.Problems.Add(new PositionedProblem(
                        $"SM0035|'Nested' is written {nestedPosition}, so the generator cannot bake it. " +
                        "Write it as a plain statement of the configuration lambda.",
                        LocationInfo.CreateFrom(access)));

                    continue;
                }

                if (model.GetConstantValue(nestedCall.ArgumentList.Arguments[0].Expression, cancellationToken)
                        is { HasValue: true, Value: int depth })
                {
                    surfaces.NestedByConfigurator[configuratorName] = depth;
                }
                else
                {
                    surfaces.Problems.Add(new PositionedProblem(
                        "SM0035|'Nested' takes a depth the generator cannot read as a constant, so it cannot be baked.",
                        LocationInfo.CreateFrom(access)));
                }

                continue;
            }

            // m.List — a property whose type is the MapExpression of one implicit map.
            if (model.GetSymbolInfo(access, cancellationToken).Symbol is not IPropertySymbol { Type: INamedTypeSymbol handle }
                || !SymbolEqualityComparer.Default.Equals(handle.OriginalDefinition, mapExpression.OriginalDefinition)
                || handle.TypeArguments.Length != 2
                || handle.TypeArguments[0] is not INamedTypeSymbol source
                || handle.TypeArguments[1] is not INamedTypeSymbol destination)
            {
                continue;
            }

            if (DescribeUnbakeablePosition(access, stopAt: lambda) is { } position)
            {
                surfaces.Problems.Add(new PositionedProblem(
                    $"SM0035|the configuration of '{source.Name}' to '{destination.Name}' is written {position}, " +
                    "so the generator cannot bake it. Write it as a plain statement of the configuration lambda, " +
                    "and put any condition inside the value.",
                    LocationInfo.CreateFrom(access)));

                continue;
            }

            ChainInfo chain = ReadChain(
                model, access, mapExpression, memberOptions, allMemberOptions, mapOptions,
                source, destination, allowNullCollections: false, cancellationToken);

            surfaces.Add(
                FullName(source) + "->" + FullName(destination),
                new SurfaceEntry(chain.Forward, configurator, LocationInfo.CreateFrom(access)),
                source.Name,
                destination.Name);
        }
    }

    // ---------------------------------------------------------------------
    // BUILDING THE IMPLICIT MAPS
    // ---------------------------------------------------------------------

    /// <summary>
    /// Builds every implicit map of the set — the declared pairs and, below each, the nested pairs
    /// the marker's depth asks for — into <paramref name="maps"/>, after every explicit map is in
    /// <paramref name="seen"/> so that an explicit declaration always wins.
    /// </summary>
    private static void BuildImplicitMaps(
        Compilation compilation,
        DeclarationSet set,
        DeclarationScope scope,
        ClassDefaults defaults,
        ConversionTable conversions,
        List<MemberConventions.Convention> conventions,
        List<IgnoreRule> ignores,
        List<string> declaredProblems,
        Dictionary<string, MapModel> explicitByKey,
        HashSet<string> seen,
        ImmutableArray<MapModel>.Builder maps,
        List<PositionedProblem> problems,
        ImmutableArray<DeclaredMapModel>.Builder declarations)
    {
        var built = new Dictionary<string, MapModel>(StringComparer.Ordinal);
        var order = new List<string>();

        // Which members each map lost to the depth cap or a cycle, settled after everything is built.
        var cut = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        // Surfaces that configured a pair somebody DECLARED: the class wins, the lambda is dead (SM0051).
        foreach (string configuredPair in set.Surfaces.Pairs)
        {
            if (explicitByKey.TryGetValue(configuredPair, out MapModel declared) && set.Surfaces.TryGet(configuredPair, out SurfaceEntry entry))
            {
                problems.Add(new PositionedProblem(
                    $"SM0051|'{declared.SourceName}' to '{declared.DestinationName}' is declared by " +
                    $"'{ShortName(declared.DeclaredBy)}', so the Mapping(...) configuration in " +
                    $"'{entry.Configurator.Name}' for that pair does nothing. Delete it, or drop the CreateMap.",
                    entry.Location));
            }
        }

        foreach (ImplicitSource root in set.Implicit)
        {
            // The depth the closing type asked for with m.Nested(n) — or, when the pair is configured
            // from ANOTHER type (an entity configuring the repository that closes the marker over it),
            // the depth that configurator asked for. The marker's own depth otherwise.
            int cap = set.Surfaces.NestedByConfigurator.TryGetValue(FullName(root.ClosingType), out int asked)
                ? asked
                : set.Surfaces.TryGet(root.Key, out SurfaceEntry configured)
                  && set.Surfaces.NestedByConfigurator.TryGetValue(FullName(configured.Configurator), out int askedByConfigurator)
                    ? askedByConfigurator
                    : root.Nested;

            if (explicitByKey.TryGetValue(root.Key, out MapModel replaced))
            {
                problems.Add(new PositionedProblem(
                    $"SM0047|the implicit map from '{root.Source.Name}' to '{root.Destination.Name}' declared by " +
                    $"'{root.ClosingType.Name}' is replaced by the one in '{ShortName(replaced.DeclaredBy)}'",
                    root.Location));

                // The map is the class's; the pairs BELOW it are still the marker's to declare.
                Below(replaced, root, depth: 0, cap, ImmutableHashSet<string>.Empty.Add(root.Key));
                continue;
            }

            if (seen.Contains(root.Key))
                continue;   // an open generic closure, or a pair already reached from another root

            Build(root.Source, root.Destination, root, depth: 0, cap, path: ImmutableHashSet<string>.Empty);
        }

        foreach (string key in order)
        {
            MapModel map = built[key];

            if (cut.TryGetValue(key, out HashSet<string>? lost))
            {
                map = map.WithNested(map.NestedProperties
                    .Where(nested => !lost.Contains(nested.Destination))
                    .ToImmutableArray());
            }

            maps.Add(map);
        }

        void Build(INamedTypeSymbol source, INamedTypeSymbol destination, ImplicitSource root, int depth, int cap, ImmutableHashSet<string> path)
        {
            string key = FullName(source) + "->" + FullName(destination);

            Refinements refinements = Refinements.Empty;
            string? configuredBy = null;

            if (set.Surfaces.TryGet(key, out SurfaceEntry entry))
            {
                refinements = entry.Refinements;
                configuredBy = FullName(entry.Configurator);
            }

            var nestedPairs = new List<(string Key, INamedTypeSymbol Source, INamedTypeSymbol Destination, string Member)>();

            MapModel map = BuildMapModel(
                compilation,
                source,
                destination,
                root.Location,
                isReverse: root.IsReverse,
                caseSensitive: defaults.CaseSensitive ?? false,
                allowNullCollections: defaults.AllowNullCollections ?? false,
                flattening: root.Flattening ?? defaults.Flattening ?? true,
                naming: defaults.Naming,
                refinements: refinements,
                unresolvedBases: ImmutableArray<string>.Empty,
                conversions: conversions,
                memberConventions: conventions,
                declaredProblems: declaredProblems,
                declaredBy: scope.Name,
                ignoreRules: ignores,
                nestedPairs: nestedPairs,
                isImplicit: true,
                configuredBy: configuredBy);

            seen.Add(key);
            built[key] = map;
            order.Add(key);

            declarations.Add(new DeclaredMapModel(
                map.SourceType, map.DestinationType,
                refinements.Ignored, refinements.Conditioned, refinements.IncludedBases, refinements.IncludedDerived,
                refinements.Customized, refinements.AsConcrete, refinements.ConstructsWithFactory,
                refinements.ConvertsWithExpression, refinements.HasBeforeMap, refinements.HasAfterMap,
                refinements.HasAllMembersCondition,
                caseSensitive: null, allowNullCollections: null, flattening: root.Flattening,
                ImmutableArray<string>.Empty, ImmutableArray<string>.Empty,
                isImplicit: true, configuredBy: configuredBy));

            ImmutableHashSet<string> below = path.Add(key);

            foreach ((string nestedKey, INamedTypeSymbol nestedSource, INamedTypeSymbol nestedDestination, string member) in nestedPairs)
            {
                // A CYCLE closes here: the pair is an ancestor of this very map. Cut the member and
                // say so — a cycle in a DTO graph is ordinary when the framework asked for nesting.
                if (below.Contains(nestedKey))
                {
                    Cut(key, member);

                    problems.Add(new PositionedProblem(
                        $"SM0048|'{map.DestinationName}.{member}' is not mapped: nesting it would map " +
                        $"'{nestedSource.Name}' to '{nestedDestination.Name}' inside itself. The member is left " +
                        "at its default; map it with ForMember if it is wanted.",
                        root.Location));

                    continue;
                }

                // Declared somewhere — by a mapper class, a package, or another root: used as it is. An
                // EXPLICIT one — a child customized once for every parent — still gets implicit maps for
                // the pairs below it; nothing about customizing a child says its own children are declared.
                if (seen.Contains(nestedKey))
                {
                    if (explicitByKey.TryGetValue(nestedKey, out MapModel declared) && depth + 1 <= cap)
                        Below(declared, root, depth + 1, cap, below.Add(nestedKey));

                    continue;
                }

                if (depth + 1 > cap)
                {
                    Cut(key, member);
                    continue;
                }

                if (nestedDestination.TypeKind == TypeKind.Interface || nestedDestination.IsAbstract)
                {
                    Cut(key, member);
                    continue;
                }

                Build(nestedSource, nestedDestination, root, depth + 1, cap, below);
            }
        }

        // The nested pairs of an EXPLICIT map reached through nesting, declared implicitly where nothing
        // declares them. The map's own analysis already settled which members nest (a customized member does
        // not), so its nested properties are the list; their types come back from the names it kept.
        void Below(MapModel declared, ImplicitSource root, int depth, int cap, ImmutableHashSet<string> path)
        {
            foreach (NestedProperty nested in declared.NestedProperties)
            {
                if (path.Contains(nested.Key) || depth + 1 > cap)
                    continue;

                if (seen.Contains(nested.Key))
                {
                    if (explicitByKey.TryGetValue(nested.Key, out MapModel deeper))
                        Below(deeper, root, depth + 1, cap, path.Add(nested.Key));

                    continue;
                }

                if (ResolveDisplayName(compilation, nested.SourceElementType) is not INamedTypeSymbol nestedSource
                    || ResolveDisplayName(compilation, nested.DestinationElementType) is not INamedTypeSymbol nestedDestination
                    || nestedDestination.TypeKind == TypeKind.Interface || nestedDestination.IsAbstract)
                {
                    continue;   // left to the explicit map's own SM0011, which names the pair
                }

                Build(nestedSource, nestedDestination, root, depth + 1, cap, path);
            }
        }

        void Cut(string mapKey, string member)
        {
            if (!cut.TryGetValue(mapKey, out HashSet<string>? members))
                cut[mapKey] = members = new HashSet<string>(StringComparer.Ordinal);

            members.Add(member);
        }
    }
}
