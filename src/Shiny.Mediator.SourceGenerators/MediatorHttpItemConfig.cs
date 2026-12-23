namespace Shiny.Mediator.SourceGenerators;

public class MediatorHttpItemConfig
{
    public string Namespace { get; set; } = null!;
    public string? ContractPrefix { get; set; }
    public string? ContractPostfix { get; set; }
    public bool GenerateModelsOnly { get; set; }
    public bool UseInternalClasses { get; set; }
    public bool GenerateJsonConverters { get; set; }

    /// <summary>
    /// With <see cref="GenerateJsonConverters"/>: the generated resolver wires <c>List&lt;T&gt;</c> and <c>T[]</c> of a model only
    /// where generated code reads or writes that collection through the options (a model member, a request body, a response).
    /// Without it every model gets both, which costs a generic instantiation per model in AOT/ReadyToRun code even if
    /// nothing ever asks for it. Code outside the generator that serializes another model collection brings its own type info.
    /// </summary>
    public bool UsedCollectionsOnly { get; set; }

    /// <summary>
    /// With <see cref="GenerateJsonConverters"/>: a value the document does not declare reads as if it were not there, instead of
    /// failing the whole response. For clients that must keep working against a newer server.
    /// <list type="bullet">
    /// <item>An unknown enum value becomes <c>default</c> for <c>E</c>, <c>null</c> for <c>E?</c> and is left out of a
    /// <c>List&lt;E&gt;</c> member; every spelling of a known one is read - name in any casing, or number. See
    /// <see cref="OpenApiEnumJson"/>.</item>
    /// <item>An unknown discriminator of a polymorphic model reads as <c>null</c>. A missing one still fails.</item>
    /// <item>The enums carry no <c>[JsonConverter]</c>: NativeAOT would keep the attribute's converter for every enum. Without it,
    /// reflection-based System.Text.Json and source-generated contexts outside the generator write a string enum as its number.</item>
    /// </list>
    /// </summary>
    public bool IgnoreUnknownValues { get; set; }

    /// <summary>Generated converters and resolver read and write enums through <see cref="OpenApiEnumJson"/>.</summary>
    public bool EnumsThroughHelpers => this.IgnoreUnknownValues && this.GenerateJsonConverters;

    /// <summary>
    /// Path of an operation list (one operationId or component schema name per line, relative to the OpenAPI file): only
    /// these operations, these schemas and the schemas they reach are generated. Null generates the whole document.
    /// </summary>
    public string? Operations { get; set; }

    /// <summary>Name numeric enum members from x-enumNames / x-enum-varnames and add [Flags] for x-enumFlags.</summary>
    public bool UseEnumNames { get; set; }
}