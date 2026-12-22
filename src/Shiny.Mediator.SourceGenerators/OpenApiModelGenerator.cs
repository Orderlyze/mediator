using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Microsoft.OpenApi;

namespace Shiny.Mediator.SourceGenerators;


public class OpenApiModelGenerator(MediatorHttpItemConfig config, SourceProductionContext context, Compilation compilation)
{
    readonly string accessor = config.UseInternalClasses ? "internal" : "public";
    readonly HashSet<string> generatedTypes = new();
    readonly HashSet<string> convertedTypes = new();
    readonly Dictionary<string, bool> enumTypes = new();

    public MediatorHttpItemConfig Config => config;
    public SourceProductionContext Context => context;
    public Compilation Compilation { get; private set; } = compilation;

    /// <summary>Names (unqualified) of every type the model generator has emitted for this item.</summary>
    public IReadOnlyCollection<string> GeneratedTypeNames => this.generatedTypes;

    /// <summary>
    /// Fully-qualified names (without the leading <c>global::</c>) of every type for which a
    /// per-type <see cref="System.Text.Json.Serialization.JsonConverter{T}"/> was emitted via
    /// <see cref="JsonConverterSourceGenerator.GenerateJsonConverter"/>. The OpenAPI resolver
    /// emitter consumes this set to know which types it can wire via
    /// <see cref="System.Text.Json.Serialization.Metadata.JsonMetadataServices.CreateValueInfo{T}(System.Text.Json.JsonSerializerOptions,System.Text.Json.Serialization.JsonConverter)"/>.
    /// </summary>
    public ISet<string> ConvertedTypeNames => this.convertedTypes;

    /// <summary>
    /// Map of FQN → isStringEnum for every enum the model generator emits (component enums are known
    /// from <see cref="SetComponents"/> on, inline enums once generated). Each enum comes with a static
    /// <c>{Enum}Json</c> helper that the per-type converters call directly, see <see cref="GetEnumJsonHelper"/>.
    /// </summary>
    public IDictionary<string, bool> EnumTypeNames => this.enumTypes;

    /// <summary>
    /// FQNs of the enums that some generated code reaches through the
    /// <see cref="System.Text.Json.JsonSerializerOptions"/> instead of their helper: a request body, a
    /// response, or a member shape the per-type converters don't inline (anything but E, E? and List&lt;E&gt;).
    /// Only these get resolver entries — each entry instantiates System.Text.Json's generic converter and
    /// metadata machinery for that one value type, which AOT/ReadyToRun compile separately per enum.
    /// </summary>
    public IReadOnlyCollection<string> EnumsNeedingTypeInfo => this.enumsNeedingTypeInfo;
    readonly HashSet<string> enumsNeedingTypeInfo = new(StringComparer.Ordinal);

    /// <summary>
    /// The static <c>{Enum}Json</c> helper of a generated enum, null for any other type. Takes the type
    /// as the models declare it: <c>global::</c>-qualified, or bare for inline enums (same namespace).
    /// </summary>
    public string? GetEnumJsonHelper(string typeName)
        => GetEnumName(typeName) is { } fqn ? $"global::{fqn}Json" : null;

    /// <summary>Scalars (string, int, Guid, DateOnly ...) generated code reads or writes through the options.</summary>
    public IReadOnlyCollection<string> ScalarTypeNames => this.scalars;

    /// <summary>Value-type scalars generated code reads or writes as <c>Nullable&lt;T&gt;</c> through the options.</summary>
    public IReadOnlyCollection<string> NullableScalarTypeNames => this.nullableScalars;

    /// <summary>Element types of every <c>List&lt;T&gt;</c> generated code reads or writes through the options.</summary>
    public IReadOnlyCollection<string> ListElementTypeNames => this.listElements;

    /// <summary>Element types of every <c>T[]</c> generated code reads or writes through the options.</summary>
    public IReadOnlyCollection<string> ArrayElementTypeNames => this.arrayElements;

    /// <summary>Value types of every <c>Dictionary&lt;string, V&gt;</c> (additionalProperties) generated code reads or writes through the options.</summary>
    public IReadOnlyCollection<string> DictionaryValueTypeNames => this.dictionaryValues;

    readonly HashSet<string> scalars = new(StringComparer.Ordinal);
    readonly HashSet<string> nullableScalars = new(StringComparer.Ordinal);
    readonly HashSet<string> listElements = new(StringComparer.Ordinal);
    readonly HashSet<string> arrayElements = new(StringComparer.Ordinal);
    readonly HashSet<string> dictionaryValues = new(StringComparer.Ordinal);

    /// <summary>
    /// Records a type that generated code reads or writes through the options (a converter member, a
    /// response), so the resolver can provide its metadata: every scalar, list, array and
    /// <c>Dictionary&lt;string, V&gt;</c> in it, at any depth. Models and enums are covered on their own.
    /// </summary>
    public void RequireTypeInfo(string typeName) => this.Require(SyntaxFactory.ParseTypeName(typeName));

    /// <summary>Records the type of every property a generated converter of <paramref name="typeSymbol"/> reads or writes.</summary>
    /// <remarks>
    /// Not called in this fork: the generated converters report exactly the members they hand to the
    /// options (<see cref="RequireTypeInfo"/> as their throughOptions callback), so enums and model
    /// collections the converters write themselves get no resolver entry.
    /// </remarks>
    public void RequireMemberTypeInfo(INamedTypeSymbol typeSymbol)
    {
        for (var current = typeSymbol; current != null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        {
            foreach (var property in current.GetMembers().OfType<IPropertySymbol>())
            {
                if (!property.IsStatic && !property.IsIndexer)
                    this.RequireTypeInfo(property.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
            }
        }
    }

    void Require(TypeSyntax type)
    {
        var name = type.ToString();
        if (ScalarConverter(name) != null)
        {
            this.scalars.Add(name);
            return;
        }
        if (GetEnumName(name) is { } enumName)
        {
            this.enumsNeedingTypeInfo.Add(enumName);
            return;
        }

        switch (type)
        {
            case NullableTypeSyntax nullable:
                var inner = nullable.ElementType.ToString();
                if (ScalarConverter(inner) == null)
                    this.Require(nullable.ElementType); // enums (above) and models (on their own)
                else if (IsReferenceScalar(inner))
                    this.scalars.Add(inner);
                else
                {
                    // System.Text.Json configures T? by asking the options for T (JsonTypeInfo.Configure), so a scalar the
                    // generated code only reaches as T? still needs T in the resolver.
                    this.nullableScalars.Add(inner);
                    this.scalars.Add(inner);
                }
                break;

            case ArrayTypeSyntax array when array.RankSpecifiers.Count == 1:
                this.arrayElements.Add(array.ElementType.ToString());
                this.Require(array.ElementType);
                break;

            default:
                var generic = type switch
                {
                    GenericNameSyntax g => g,
                    QualifiedNameSyntax { Right: GenericNameSyntax g } => g,
                    AliasQualifiedNameSyntax { Name: GenericNameSyntax g } => g,
                    _ => null
                };
                if (generic == null)
                    break;

                var args = generic.TypeArgumentList.Arguments;
                if (args.Count == 1 && name.StartsWith(ListPrefix, StringComparison.Ordinal))
                {
                    this.listElements.Add(args[0].ToString());
                    this.Require(args[0]);
                }
                else if (args.Count == 2 && name.StartsWith(DictionaryPrefix, StringComparison.Ordinal) && args[0].ToString() == "string")
                {
                    this.scalars.Add("string"); // the dictionary's key metadata
                    this.dictionaryValues.Add(args[1].ToString());
                    this.Require(args[1]);
                }
                break;
        }
    }

    const string ListPrefix = "global::System.Collections.Generic.List<";
    const string DictionaryPrefix = "global::System.Collections.Generic.Dictionary<";

    static bool IsReferenceScalar(string type) => type is "string" or "global::System.Uri" or "byte[]";

    /// <summary>The <c>JsonMetadataServices</c> converter property for a scalar, null for anything else.</summary>
    public static string? ScalarConverter(string type) => type switch
    {
        "bool" => "BooleanConverter",
        "byte" => "ByteConverter",
        "sbyte" => "SByteConverter",
        "short" => "Int16Converter",
        "ushort" => "UInt16Converter",
        "int" => "Int32Converter",
        "uint" => "UInt32Converter",
        "long" => "Int64Converter",
        "ulong" => "UInt64Converter",
        "float" => "SingleConverter",
        "double" => "DoubleConverter",
        "decimal" => "DecimalConverter",
        "char" => "CharConverter",
        "string" => "StringConverter",
        "byte[]" => "ByteArrayConverter",
        "global::System.Guid" => "GuidConverter",
        "global::System.DateTime" => "DateTimeConverter",
        "global::System.DateTimeOffset" => "DateTimeOffsetConverter",
        "global::System.DateOnly" => "DateOnlyConverter",
        "global::System.TimeOnly" => "TimeOnlyConverter",
        "global::System.TimeSpan" => "TimeSpanConverter",
        "global::System.Uri" => "UriConverter",
        _ => null
    };

    string? GetEnumName(string typeName)
    {
        var fqn = typeName.StartsWith("global::", StringComparison.Ordinal)
            ? typeName.Substring("global::".Length)
            : typeName.Contains(".") ? typeName : $"{config.Namespace}.{typeName}";
        return this.enumTypes.ContainsKey(fqn) ? fqn : null;
    }

    public void UpdateCompilation(Compilation newCompilation) => Compilation = newCompilation;


    IDictionary<string, IOpenApiSchema> components = new Dictionary<string, IOpenApiSchema>();
    OpenApiPolymorphism polymorphism = new();

    /// <summary>
    /// Registers the document's component schemas so <c>allOf</c> parents can be generated ahead of
    /// their children and discriminated hierarchies can be resolved.
    /// </summary>
    public void SetComponents(IDictionary<string, IOpenApiSchema> schemas, Action<string> warn)
    {
        this.components = schemas;
        this.polymorphism = OpenApiPolymorphism.Analyze(schemas, warn);

        // a model's converter can be written before an enum it references is generated
        foreach (var schema in schemas)
        {
            if (IsGeneratableEnum(schema.Value))
                this.enumTypes[$"{config.Namespace}.{schema.Key.Pascalize().ToSafeIdentifier()}"] = IsStringEnum(schema.Value);
        }
    }


    public void GenerateModel(string name, IOpenApiSchema schema, bool isComponent = false)
    {
        var className = name.Pascalize().ToSafeIdentifier();

        if (this.generatedTypes.Add(className))
        {
            var componentName = isComponent ? name : null;
            if (IsGeneratableEnum(schema))
            {
                GenerateEnum(className, schema);
            }
            else if (
                schema.Type?.HasFlag(JsonSchemaType.Object) == true || 
                schema.Properties?.Count > 0 ||
                (componentName != null && (this.polymorphism.Bases.ContainsKey(componentName) || this.polymorphism.Variants.ContainsKey(componentName)))
            )
            {
                GenerateClass(className, schema, componentName);
            }
        }
    }


    /// <summary>
    /// Only string and integral enums map to a C# enum. Anything else (e.g. boolean "const" style
    /// enums like <c>type: boolean, enum: [false]</c>) falls back to the schema's plain type.
    /// </summary>
    static bool IsGeneratableEnum(IOpenApiSchema schema)
    {
        var values = schema.Enum?.Where(x => x != null).ToList();
        if (values == null || values.Count == 0)
            return false;

        if (values.All(x => x!.GetValueKind() == System.Text.Json.JsonValueKind.String))
            return true;

        return values.All(x => TryGetEnumNumber(x!, out _));
    }


    static bool IsStringEnum(IOpenApiSchema schema)
    {
        var firstValue = schema.Enum?.FirstOrDefault();
        return firstValue != null && firstValue.GetValueKind() == System.Text.Json.JsonValueKind.String;
    }


    // YAML documents surface numbers as decimal-backed JsonValues, so GetValue<int>() throws - parse the raw json instead
    static bool TryGetEnumNumber(System.Text.Json.Nodes.JsonNode node, out long value)
    {
        value = 0;
        if (node.GetValueKind() != System.Text.Json.JsonValueKind.Number)
            return false;

        if (!Decimal.TryParse(node.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d))
            return false;

        // values outside the int range widen the enum to long
        if (d != Decimal.Truncate(d) || d < Int64.MinValue || d > Int64.MaxValue)
            return false;

        value = (long)d;
        return true;
    }


    bool ReferencesPolymorphicBase(IOpenApiSchema schema)
        => schema is OpenApiSchemaReference reference
            ? reference.Reference.Id != null && this.polymorphism.Bases.ContainsKey(reference.Reference.Id)
            : schema.OneOf?.Any(ReferencesPolymorphicBase) == true || schema.AnyOf?.Any(ReferencesPolymorphicBase) == true;

    static bool AllowsNull(IOpenApiSchema schema)
        => schema.Type?.HasFlag(JsonSchemaType.Null) == true ||
           schema.OneOf?.Any(x => x.Type == JsonSchemaType.Null) == true ||
           schema.AnyOf?.Any(x => x.Type == JsonSchemaType.Null) == true;


    static List<long> GetNumericEnumValues(IOpenApiSchema schema)
    {
        var values = new List<long>();
        foreach (var ev in schema.Enum!.Where(x => x != null))
        {
            TryGetEnumNumber(ev!, out var value);
            values.Add(value);
        }
        return values;
    }


    // Value{n} / ValueMinus{n}, or - with UseEnumNames - the names from x-enumNames (NSwag) / x-enum-varnames (AutoRest)
    // when the extension lines up one-to-one with the values
    List<string> GetNumericEnumMemberNames(IOpenApiSchema schema, List<long> values)
    {
        var names = config.UseEnumNames
            ? GetExtensionStrings(schema, "x-enumNames") ?? GetExtensionStrings(schema, "x-enum-varnames")
            : null;

        if (names == null || names.Count != values.Count)
        {
            return values
                .Select(x => x < 0
                    ? "ValueMinus" + (-(decimal)x).ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : "Value" + x.ToString(System.Globalization.CultureInfo.InvariantCulture))
                .ToList();
        }

        var used = new HashSet<string>();
        var result = new List<string>();
        foreach (var name in names)
        {
            var memberName = name.Pascalize().ToSafeIdentifier();
            if (SyntaxFacts.GetKeywordKind(memberName) != SyntaxKind.None)
                memberName = "_" + memberName;

            var baseName = memberName;
            var i = 2;
            while (!used.Add(memberName))
                memberName = baseName + i++;

            result.Add(memberName);
        }
        return result;
    }


    static List<string>? GetExtensionStrings(IOpenApiSchema schema, string name)
    {
        if (schema.Extensions == null || !schema.Extensions.TryGetValue(name, out var extension))
            return null;

        if (extension is not JsonNodeExtension { Node: System.Text.Json.Nodes.JsonArray array })
            return null;

        var list = new List<string>();
        foreach (var item in array)
        {
            if (item is not System.Text.Json.Nodes.JsonValue value || value.GetValueKind() != System.Text.Json.JsonValueKind.String)
                return null;

            list.Add(value.GetValue<string>());
        }
        return list;
    }


    static bool GetExtensionBoolean(IOpenApiSchema schema, string name)
        => schema.Extensions != null
           && schema.Extensions.TryGetValue(name, out var extension)
           && extension is JsonNodeExtension { Node: System.Text.Json.Nodes.JsonValue value }
           && value.GetValueKind() == System.Text.Json.JsonValueKind.True;


    void GenerateEnum(string enumName, IOpenApiSchema schema)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated>");
        sb.AppendLine("// Code generated by Shiny Mediator OpenAPI Source Generator.");
        sb.AppendLine("// </auto-generated>");
        sb.AppendLine("#nullable disable");
        sb.AppendLine();
        sb.AppendLine($"namespace {config.Namespace};");
        sb.AppendLine();

        var isStringEnum = IsStringEnum(schema);
        this.enumTypes[$"{config.Namespace}.{enumName}"] = isStringEnum;

        // wire value → member, for the {Enum}Json helper below
        var wireNames = new List<(string Member, string Wire)>();

        // OmitEnumConverterAttributes: the generated converters and the resolver don't need the attribute, and NativeAOT
        // would keep its converter - System.Text.Json's generic machinery - for every enum
        var withAttribute = !(config.OmitEnumConverterAttributes && config.GenerateJsonConverters);
        if (isStringEnum)
        {
            if (withAttribute)
                sb.AppendLine($"[global::System.Text.Json.Serialization.JsonConverter(typeof(global::System.Text.Json.Serialization.JsonStringEnumConverter<global::{config.Namespace}.{enumName}>))]");
        }
        else
        {
            // Numeric enums travel as numbers on the wire. The attribute keeps every consumer
            // honest — the generated per-type converters, the resolver and reflection fallback —
            // instead of the string-by-default handling used for hand-written contracts.
            if (withAttribute)
                sb.AppendLine($"[global::System.Text.Json.Serialization.JsonConverter(typeof(global::System.Text.Json.Serialization.JsonNumberEnumConverter<global::{config.Namespace}.{enumName}>))]");
            if (config.UseEnumNames && GetExtensionBoolean(schema, "x-enumFlags"))
                sb.AppendLine("[global::System.Flags]");
        }

        var numericValues = isStringEnum ? new List<long>() : GetNumericEnumValues(schema);
        var underlyingType = numericValues.Any(x => x < Int32.MinValue || x > Int32.MaxValue) ? "long" : "int";
        var underlying = underlyingType == "long" ? " : long" : String.Empty;

        sb.AppendLine(Constants.GeneratedCodeAttributeString);
        sb.AppendLine($"{accessor} enum {enumName}{underlying}");
        sb.AppendLine("{");

        if (isStringEnum)
        {
            var memberNames = new HashSet<string>();
            foreach (var ev in schema.Enum!)
            {
                if (ev != null)
                {
                    var strValue = ev.GetValue<string>();
                    var memberName = strValue;

                    // values like "Too Many Requests" aren't valid members - sanitize and map back to the wire value
                    if (!SyntaxFacts.IsValidIdentifier(strValue) || SyntaxFacts.GetKeywordKind(strValue) != SyntaxKind.None)
                    {
                        memberName = strValue.Pascalize().ToSafeIdentifier();
                        if (SyntaxFacts.GetKeywordKind(memberName) != SyntaxKind.None)
                            memberName = "_" + memberName;
                    }

                    var baseName = memberName;
                    var i = 2;
                    while (!memberNames.Add(memberName))
                        memberName = baseName + i++;

                    if (memberName != strValue)
                        sb.AppendLine($"    [global::System.Text.Json.Serialization.JsonStringEnumMemberName(\"{strValue.Replace("\\", "\\\\").Replace("\"", "\\\"")}\")]");

                    sb.AppendLine($"    {memberName},");
                    wireNames.Add((memberName, strValue));
                }
            }
        }
        else
        {
            var memberNames = GetNumericEnumMemberNames(schema, numericValues);
            for (var i = 0; i < numericValues.Count; i++)
                sb.AppendLine($"    {memberNames[i]} = {numericValues[i].ToString(System.Globalization.CultureInfo.InvariantCulture)},");
        }

        sb.AppendLine("}");

        if (config.GenerateJsonConverters)
            AppendEnumJsonHelper(sb, enumName, isStringEnum, underlyingType, wireNames);

        context.AddSource(GetFileName(enumName), SourceText.From(sb.ToString(), Encoding.UTF8));
    }


    /// <summary>
    /// Static <c>{Enum}Json</c> helper the per-type converters call for members of this enum. It reads
    /// and writes exactly the wire format of the document — the declared strings, or integers — with
    /// plain code. That keeps System.Text.Json's generic converter and metadata types from being
    /// instantiated for every enum, which AOT/ReadyToRun compile separately per value type (some 100 KB
    /// each). Any other input (another spelling, a number for a string enum) goes to the options'
    /// own metadata for the enum when there is one (reflection, the enum's [JsonConverter], app
    /// converters), and is a <see cref="System.Text.Json.JsonException"/> otherwise.
    /// <para>
    /// With <see cref="MediatorHttpItemConfig.LenientEnums"/> the helper reads those other spellings itself:
    /// any member name in any casing (and flag combinations) through the non-generic
    /// <see cref="System.Enum.TryParse(System.Type, string, bool, out object)"/>, for string enums also the
    /// wire names in any casing and any integer. It never asks the options then, so no reflection and no
    /// resolver entry is involved, and a resolver entry built on this helper cannot call back into itself.
    /// </para>
    /// <para>
    /// With <see cref="MediatorHttpItemConfig.IgnoreUnknownValues"/> the helper reads through <c>TryRead</c> instead, see
    /// <see cref="AppendTolerantEnumRead"/>.
    /// </para>
    /// </summary>
    void AppendEnumJsonHelper(StringBuilder sb, string enumName, bool isStringEnum, string underlyingType, List<(string Member, string Wire)> wireNames)
    {
        var typeRef = $"global::{config.Namespace}.{enumName}";

        sb.AppendLine();
        sb.AppendLine("/// <summary>Reads and writes the wire values of <see cref=\"" + enumName + "\"/> for the generated JSON converters.</summary>");
        sb.AppendLine("[global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
        sb.AppendLine(Constants.GeneratedCodeAttributeString);
        sb.AppendLine($"{accessor} static class {enumName}Json");
        sb.AppendLine("{");
        sb.AppendLine($"    public static void Write(global::System.Text.Json.Utf8JsonWriter writer, {typeRef} value)");
        sb.AppendLine("    {");
        if (isStringEnum)
        {
            sb.AppendLine("        switch (value)");
            sb.AppendLine("        {");
            foreach (var (member, wire) in wireNames)
                sb.AppendLine($"            case {typeRef}.{member}: writer.WriteStringValue(\"{Escape(wire)}\"); return;");
            sb.AppendLine("        }");
            sb.AppendLine("        // no member: its number, as JsonStringEnumConverter writes it");
        }
        sb.AppendLine($"        writer.WriteNumberValue(({underlyingType})value);");
        sb.AppendLine("    }");
        sb.AppendLine();
        if (config.IgnoreUnknownValues)
        {
            AppendTolerantEnumRead(sb, enumName, isStringEnum, underlyingType, wireNames);
            sb.AppendLine("}");
            return;
        }
        sb.AppendLine($"    public static {typeRef} Read(ref global::System.Text.Json.Utf8JsonReader reader, global::System.Text.Json.JsonSerializerOptions options)");
        sb.AppendLine("    {");
        var lenient = config.LenientEnums;
        if (isStringEnum)
        {
            sb.AppendLine("        if (reader.TokenType == global::System.Text.Json.JsonTokenType.String)");
            sb.AppendLine("        {");
            foreach (var (member, wire) in wireNames)
                sb.AppendLine($"            if (reader.ValueTextEquals(\"{Escape(wire)}\")) return {typeRef}.{member};");
            if (lenient)
            {
                sb.AppendLine();
                sb.AppendLine("            // LenientEnums: the wire names and member names in any casing");
                sb.AppendLine("            var text = reader.GetString();");
                foreach (var (member, wire) in wireNames)
                    sb.AppendLine($"            if (string.Equals(text, \"{Escape(wire)}\", global::System.StringComparison.OrdinalIgnoreCase)) return {typeRef}.{member};");
                sb.AppendLine($"            if (global::System.Enum.TryParse(typeof({typeRef}), text, true, out var named)) return ({typeRef})named;");
            }
            sb.AppendLine("        }");
            if (lenient)
            {
                sb.AppendLine("        // LenientEnums: an integer, as JsonStringEnumConverter reads it");
                sb.AppendLine("        if (reader.TokenType == global::System.Text.Json.JsonTokenType.Number && reader.TryGetInt32(out var number))");
                sb.AppendLine($"            return ({typeRef})number;");
            }
        }
        else
        {
            var tryGet = underlyingType == "long" ? "TryGetInt64" : "TryGetInt32";
            sb.AppendLine($"        if (reader.TokenType == global::System.Text.Json.JsonTokenType.Number && reader.{tryGet}(out var number))");
            sb.AppendLine($"            return ({typeRef})number;");
            if (lenient)
            {
                sb.AppendLine("        // LenientEnums: a member name in any casing, flag combinations included");
                sb.AppendLine($"        if (reader.TokenType == global::System.Text.Json.JsonTokenType.String && global::System.Enum.TryParse(typeof({typeRef}), reader.GetString(), true, out var named))");
                sb.AppendLine($"            return ({typeRef})named;");
            }
        }
        sb.AppendLine();
        if (!lenient)
        {
            sb.AppendLine($"        if (options.TryGetTypeInfo(typeof({typeRef}), out var typeInfo))");
            sb.AppendLine($"            return ({typeRef})global::System.Text.Json.JsonSerializer.Deserialize(ref reader, typeInfo);");
        }
        sb.AppendLine($"        throw new global::System.Text.Json.JsonException(\"The JSON value could not be converted to {config.Namespace}.{enumName}.\");");
        sb.AppendLine("    }");
        sb.AppendLine("}");
    }


    /// <summary>
    /// The reading half of the <c>{Enum}Json</c> helper with <see cref="MediatorHttpItemConfig.IgnoreUnknownValues"/>.
    /// <c>TryRead</c> reads the declared wire values (with <see cref="MediatorHttpItemConfig.LenientEnums"/> also the other
    /// spellings) and answers false for any other string or number - a value of a newer server. <c>Read</c> makes that
    /// <c>default</c> (the member <c>E</c>), <c>ReadOrNull</c> null (<c>E?</c>), and the converters leave it out of a
    /// <c>List&lt;E&gt;</c>. Numeric enums keep reading every integer, as before. Other tokens (object, array, bool) still
    /// fail: they are a broken contract, not a newer one. The helper never asks the options, so a resolver entry built on it
    /// cannot call back into itself.
    /// </summary>
    void AppendTolerantEnumRead(StringBuilder sb, string enumName, bool isStringEnum, string underlyingType, List<(string Member, string Wire)> wireNames)
    {
        var typeRef = $"global::{config.Namespace}.{enumName}";
        const string reader = "ref global::System.Text.Json.Utf8JsonReader reader, global::System.Text.Json.JsonSerializerOptions options";

        sb.AppendLine("    /// <summary>A value this document does not declare reads as <c>default</c>.</summary>");
        sb.AppendLine($"    public static {typeRef} Read({reader})");
        sb.AppendLine("        => TryRead(ref reader, options, out var value) ? value : default;");
        sb.AppendLine();
        sb.AppendLine("    /// <summary>A value this document does not declare reads as <c>null</c>.</summary>");
        sb.AppendLine($"    public static {typeRef}? ReadOrNull({reader})");
        sb.AppendLine("        => TryRead(ref reader, options, out var value) ? value : null;");
        sb.AppendLine();
        sb.AppendLine("    /// <summary>False for a string or number this document does not declare (a newer server): the caller reads it as absent.</summary>");
        sb.AppendLine($"    public static bool TryRead({reader}, out {typeRef} value)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (reader.TokenType == global::System.Text.Json.JsonTokenType.String)");
        sb.AppendLine("        {");
        if (isStringEnum)
        {
            foreach (var (member, wire) in wireNames)
                sb.AppendLine($"            if (reader.ValueTextEquals(\"{Escape(wire)}\")) {{ value = {typeRef}.{member}; return true; }}");
        }
        if (config.LenientEnums)
        {
            if (isStringEnum)
            {
                sb.AppendLine();
                sb.AppendLine("            // LenientEnums: the wire names and member names in any casing");
                sb.AppendLine("            var text = reader.GetString();");
                foreach (var (member, wire) in wireNames)
                    sb.AppendLine($"            if (string.Equals(text, \"{Escape(wire)}\", global::System.StringComparison.OrdinalIgnoreCase)) {{ value = {typeRef}.{member}; return true; }}");
                sb.AppendLine($"            if (global::System.Enum.TryParse(typeof({typeRef}), text, true, out var named)) {{ value = ({typeRef})named; return true; }}");
            }
            else
            {
                sb.AppendLine("            // LenientEnums: a member name in any casing, flag combinations included");
                sb.AppendLine($"            if (global::System.Enum.TryParse(typeof({typeRef}), reader.GetString(), true, out var named)) {{ value = ({typeRef})named; return true; }}");
            }
        }
        sb.AppendLine("            value = default;");
        sb.AppendLine("            return false;");
        sb.AppendLine("        }");
        sb.AppendLine("        if (reader.TokenType == global::System.Text.Json.JsonTokenType.Number)");
        sb.AppendLine("        {");
        if (!isStringEnum || config.LenientEnums)
        {
            var tryGet = underlyingType == "long" ? "TryGetInt64" : "TryGetInt32";
            if (isStringEnum)
                sb.AppendLine("            // LenientEnums: an integer, as JsonStringEnumConverter reads it");
            sb.AppendLine($"            if (reader.{tryGet}(out var number)) {{ value = ({typeRef})number; return true; }}");
        }
        sb.AppendLine("            value = default;");
        sb.AppendLine("            return false;");
        sb.AppendLine("        }");
        sb.AppendLine($"        throw new global::System.Text.Json.JsonException(\"The JSON value could not be converted to {config.Namespace}.{enumName}.\");");
        sb.AppendLine("    }");
    }
    


    void GenerateClass(string className, IOpenApiSchema schema, string? componentName = null)
    {
        OpenApiPolymorphicBase? polymorphicBase = null;
        OpenApiPolymorphicVariant? polymorphicVariant = null;
        if (componentName != null)
        {
            this.polymorphism.Bases.TryGetValue(componentName, out polymorphicBase);
            this.polymorphism.Variants.TryGetValue(componentName, out polymorphicVariant);
        }

        // allOf: [$ref Parent, {...}] - or the discriminated base for union style variants
        var parentComponent = polymorphicVariant?.ParentComponent;
        string? parentType = null;
        if (parentComponent == null && componentName != null)
            parentComponent = OpenApiPolymorphism.GetParent(componentName, this.components);

        if (parentComponent != null && this.components.TryGetValue(parentComponent, out var parentSchema))
        {
            // the parent must exist (and be in the compilation for json converter generation) first
            this.GenerateModel(parentComponent, parentSchema, true);
            parentType = $"global::{config.Namespace}.{parentComponent.Pascalize().ToSafeIdentifier()}";
        }
        else if (schema.AllOf?.Count == 1)
        {
            parentType = GetSchemaType(schema.AllOf[0]);
        }

        var discriminator = (polymorphicBase ?? polymorphicVariant?.Root)?.PropertyName;
        var inherited = parentComponent == null 
            ? new HashSet<string>() 
            : GetInheritedPropertyNames(parentComponent);
        
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated>");
        sb.AppendLine("// Code generated by Shiny Mediator OpenAPI Source Generator.");
        sb.AppendLine("// </auto-generated>");
        sb.AppendLine("#nullable disable");
        sb.AppendLine();
        sb.AppendLine($"namespace {config.Namespace};");
        sb.AppendLine();
        if (polymorphicBase != null)
            sb.AppendLine($"[global::System.Text.Json.Serialization.JsonConverter(typeof(global::{config.Namespace}.{className}JsonConverter))]");
        
        sb.AppendLine(Constants.GeneratedCodeAttributeString);
        sb.Append($"{accessor} {(polymorphicBase == null ? "" : "abstract ")}partial class {className}");
        sb.AppendLine(parentType == null ? "" : $" : {parentType}");
        sb.AppendLine("{");

        if (discriminator != null)
        {
            // the discriminator is always written first - receivers like System.Text.Json require it to lead the object
            // "$type" (ASP.NET Core's default) → Type
            var discriminatorName = discriminator.TrimStart('$', '@').Pascalize().ToSafeIdentifier();
            sb.AppendLine($"    [global::System.Text.Json.Serialization.JsonPropertyName(\"{Escape(discriminator)}\")]");
            sb.AppendLine("    [global::System.Text.Json.Serialization.JsonPropertyOrder(-1)]");
            if (polymorphicBase != null)
                sb.AppendLine($"    public abstract string {discriminatorName} {{ get; set; }}");
            else
                sb.AppendLine($"    public override string {discriminatorName} {{ get; set; }} = \"{Escape(polymorphicVariant!.Tag)}\";");
            sb.AppendLine();
        }

        // Generate properties
        var required = new HashSet<string>(GetSchemaParts(schema).SelectMany(x => x.Required ?? Enumerable.Empty<string>()));
        foreach (var property in GetProperties(schema))
        {
            // inherited properties are declared on the parent - redeclaring would hide them
            if (property.Key == discriminator || inherited.Contains(property.Key))
                continue;

            var propertyName = property.Key.Pascalize().ToSafeIdentifier();

            if (property.Value != null)
            {
                var propSchema = property.Value;
                string? typeName;

                // Check if this is a reference to a component schema first
                if (propSchema is OpenApiSchemaReference)
                {
                    // Use the referenced type name directly
                    typeName = GetSchemaType(propSchema);
                }
                // Check if this is a nested object (no title means it's inline)
                else if (propSchema.Type?.HasFlag(JsonSchemaType.Object) == true && propSchema.Properties != null && String.IsNullOrEmpty(propSchema.Title))
                {
                    // Generate nested type (only if not already generated)
                    typeName = className + propertyName;
                    if (generatedTypes.Add(typeName))
                    {
                        GenerateClass(typeName, propSchema);
                    }
                }
                else if (IsGeneratableEnum(propSchema) && String.IsNullOrEmpty(propSchema.Title))
                {
                    // Generate nested enum (only if not already generated)
                    typeName = className + propertyName;
                    if (generatedTypes.Add(typeName))
                    {
                        GenerateEnum(typeName, propSchema);
                    }
                }
                else
                {
                    typeName = GetSchemaType(propSchema);
                }

                if (typeName != null)
                {
                    var isRequired = required.Contains(property.Key);
                    var typeIncludesNull = OpenApiCompat.IsNullable(propSchema);
                    var isValueType = IsValueType(typeName);
                    
                    // Value types are only nullable if schema explicitly includes null
                    // Reference types are nullable if not required OR schema includes null
                    var isNullable = isValueType 
                        ? typeIncludesNull 
                        : (!isRequired || typeIncludesNull);
                    var nullableSuffix = isNullable ? "?" : String.Empty;
                    
                    if (propSchema.Deprecated)
                        sb.AppendLine("    [global::System.Obsolete(\"This property is deprecated in the OpenAPI document\")]");

                    sb.AppendLine($"    [global::System.Text.Json.Serialization.JsonPropertyName(\"{property.Key}\")]");
                    // required: must be present when reading (generated converter + reflection)
                    // (only inside discriminated hierarchies and for properties holding one, so a
                    // union is never silently read as an empty object)
                    if (isRequired && !AllowsNull(propSchema) && (polymorphicVariant != null || ReferencesPolymorphicBase(propSchema)))
                        sb.AppendLine("    [global::System.Text.Json.Serialization.JsonRequired]");
                    // optional but not nullable in the schema: leave it out rather than sending null
                    if (isNullable && !isRequired && !AllowsNull(propSchema))
                        sb.AppendLine("    [global::System.Text.Json.Serialization.JsonIgnore(Condition = global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]");
                    sb.AppendLine($"    public {typeName}{nullableSuffix} {propertyName} {{ get; set; }}");
                    sb.AppendLine();
                }
            }
        }

        sb.AppendLine("}");

        var source = sb.ToString();
        context.AddSource(GetFileName(className), SourceText.From(source, Encoding.UTF8));

        // abstract bases dispatch on the discriminator in both reflection and generated converter modes
        if (polymorphicBase != null)
            GeneratePolymorphicConverter(className, polymorphicBase);

        // Generate JSON converter if requested
        if (config.GenerateJsonConverters)
        {
            try
            {
                // Parse the generated source code and add it to compilation so we can get the type symbol
                var parseOptions = Compilation.SyntaxTrees.FirstOrDefault()?.Options as Microsoft.CodeAnalysis.CSharp.CSharpParseOptions ?? Microsoft.CodeAnalysis.CSharp.CSharpParseOptions.Default;
                var syntaxTree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(
                    source, 
                    parseOptions,
                    cancellationToken: context.CancellationToken
                );
                UpdateCompilation(Compilation.AddSyntaxTrees(syntaxTree));
                
                var fullyQualifiedTypeName = $"{config.Namespace}.{className}";
                if (polymorphicBase != null)
                {
                    // the dispatching converter above stands in for the per-type converter
                    this.convertedTypes.Add(fullyQualifiedTypeName);
                }
                else
                {
                    var typeSymbol = Compilation.GetTypeByMetadataName(fullyQualifiedTypeName);
                    if (typeSymbol != null)
                    {
                        JsonConverterSourceGenerator.GenerateJsonConverter(context, typeSymbol, this.GetEnumJsonHelper, this.RequireTypeInfo, config.IgnoreUnknownValues);
                        this.convertedTypes.Add(fullyQualifiedTypeName);
                    }
                }
            }
            catch
            {
                // TODO: I need to log this out properly
                // If we can't generate the JSON converter, just skip it silently
                // This might happen for complex types or if there are other issues
            }
        }
    }


    void GeneratePolymorphicConverter(string className, OpenApiPolymorphicBase info)
    {
        var typeRef = $"global::{config.Namespace}.{className}";
        var tagName = Escape(info.PropertyName);

        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated>");
        sb.AppendLine("// Code generated by Shiny Mediator OpenAPI Source Generator.");
        sb.AppendLine("// </auto-generated>");
        sb.AppendLine("#nullable disable");
        sb.AppendLine();
        sb.AppendLine("using System.Text.Json;");
        sb.AppendLine("using System.Text.Json.Serialization.Metadata;");
        sb.AppendLine();
        sb.AppendLine($"namespace {config.Namespace};");
        sb.AppendLine();
        sb.AppendLine("/// <summary>");
        sb.AppendLine($"/// Reads the \"{tagName}\" discriminator (anywhere in the object) and hands the payload to the matching");
        sb.AppendLine("/// variant's own JsonTypeInfo - reflection or generated, whichever the options resolve.");
        sb.AppendLine("/// </summary>");
        sb.AppendLine(Constants.GeneratedCodeAttributeString);
        sb.AppendLine($"{accessor} sealed class {className}JsonConverter : global::System.Text.Json.Serialization.JsonConverter<{typeRef}>");
        sb.AppendLine("{");
        sb.AppendLine($"    public override {typeRef} Read(ref Utf8JsonReader reader, global::System.Type typeToConvert, JsonSerializerOptions options)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (reader.TokenType == JsonTokenType.Null)");
        sb.AppendLine("            return null;");
        sb.AppendLine();
        sb.AppendLine("        if (reader.TokenType != JsonTokenType.StartObject)");
        sb.AppendLine("            throw new JsonException(\"Expected StartObject token\");");
        sb.AppendLine();
        sb.AppendLine("        var discriminator = ReadDiscriminator(reader);");
        sb.AppendLine("        switch (discriminator)");
        sb.AppendLine("        {");
        foreach (var variant in info.Variants)
        {
            sb.AppendLine($"            case \"{Escape(variant.Key)}\":");
            sb.AppendLine($"                return Deserialize<{VariantType(variant.Value)}>(ref reader, options);");
        }
        if (info.DefaultVariant != null)
        {
            // OpenAPI 3.2 discriminator.defaultMapping - missing or unmapped values fall back to this variant
            sb.AppendLine("            default:");
            sb.AppendLine($"                return Deserialize<{VariantType(info.DefaultVariant)}>(ref reader, options);");
        }
        else
        {
            sb.AppendLine("            case null:");
            sb.AppendLine($"                throw new JsonException(\"Missing '{tagName}' discriminator for {className}\");");
            sb.AppendLine("            default:");
        }

        if (info.DefaultVariant == null && config.IgnoreUnknownValues)
        {
            // a variant of a newer server reads as null instead of failing the response (a list keeps the null element)
            sb.AppendLine("                // IgnoreUnknownValues: a variant this document does not declare reads as null");
            sb.AppendLine("                reader.Skip();");
            sb.AppendLine("                return null;");
        }
        else if (info.DefaultVariant == null)
        {
            sb.AppendLine($"                throw new JsonException($\"Unknown '{tagName}' discriminator '{{discriminator}}' for {className}\");");
        }
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine($"    public override void Write(Utf8JsonWriter writer, {typeRef} value, JsonSerializerOptions options)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (value == null)");
        sb.AppendLine("        {");
        sb.AppendLine("            writer.WriteNullValue();");
        sb.AppendLine("            return;");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine("        // exact type match - an intermediate variant must not swallow its subclasses");
        sb.AppendLine("        var type = value.GetType();");
        foreach (var variant in info.Variants)
        {
            var variantType = VariantType(variant.Value);
            sb.AppendLine($"        if (type == typeof({variantType}))");
            sb.AppendLine("        {");
            sb.AppendLine($"            Serialize(writer, ({variantType})value, options);");
            sb.AppendLine("            return;");
            sb.AppendLine("        }");
        }
        sb.AppendLine($"        throw new JsonException($\"'{{type}}' is not a known '{tagName}' variant of {className}\");");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    static T Deserialize<T>(ref Utf8JsonReader reader, JsonSerializerOptions options)");
        sb.AppendLine("        => JsonSerializer.Deserialize(ref reader, (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T)));");
        sb.AppendLine();
        sb.AppendLine("    static void Serialize<T>(Utf8JsonWriter writer, T value, JsonSerializerOptions options)");
        sb.AppendLine("        => JsonSerializer.Serialize(writer, value, (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T)));");
        sb.AppendLine();
        sb.AppendLine("    // reader is a copy - scanning ahead leaves the caller's position untouched");
        sb.AppendLine("    static string ReadDiscriminator(Utf8JsonReader reader)");
        sb.AppendLine("    {");
        sb.AppendLine("        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)");
        sb.AppendLine("        {");
        sb.AppendLine($"            var isDiscriminator = reader.ValueTextEquals(\"{tagName}\");");
        sb.AppendLine("            reader.Read();");
        sb.AppendLine("            if (isDiscriminator)");
        sb.AppendLine("                return reader.TokenType == JsonTokenType.String ? reader.GetString() : null;");
        sb.AppendLine();
        sb.AppendLine("            reader.Skip();");
        sb.AppendLine("        }");
        sb.AppendLine("        return null;");
        sb.AppendLine("    }");
        sb.AppendLine("}");

        context.AddSource(GetFileName(className + "JsonConverter"), SourceText.From(sb.ToString(), Encoding.UTF8));
    }


    string VariantType(string componentName) 
        => $"global::{config.Namespace}.{componentName.Pascalize().ToSafeIdentifier()}";


    /// <summary>The schema itself plus its inline (non-$ref) allOf members, which all contribute properties.</summary>
    static IEnumerable<IOpenApiSchema> GetSchemaParts(IOpenApiSchema schema)
    {
        yield return schema;
        if (schema.AllOf != null)
        {
            foreach (var part in schema.AllOf)
            {
                if (part is not OpenApiSchemaReference)
                    yield return part;
            }
        }
    }


    static IEnumerable<KeyValuePair<string, IOpenApiSchema>> GetProperties(IOpenApiSchema schema)
    {
        var seen = new HashSet<string>();
        foreach (var part in GetSchemaParts(schema))
        {
            if (part.Properties == null)
                continue;

            foreach (var property in part.Properties)
            {
                if (seen.Add(property.Key))
                    yield return property;
            }
        }
    }


    HashSet<string> GetInheritedPropertyNames(string componentName)
    {
        var names = new HashSet<string>();
        var visited = new HashSet<string>();
        string? current = componentName;
        while (current != null && visited.Add(current) && this.components.TryGetValue(current, out var schema))
        {
            foreach (var property in GetProperties(schema))
                names.Add(property.Key);

            current = this.polymorphism.Variants.TryGetValue(current, out var variant)
                ? variant.ParentComponent
                : OpenApiPolymorphism.GetParent(current, this.components);
        }
        return names;
    }


    static string Escape(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"");


    string? GetSchemaType(IOpenApiSchema schema)
    {
        string? type = null;
        if (schema is OpenApiSchemaReference schemaRef && !String.IsNullOrWhiteSpace(schemaRef.Reference.Id))
        {
            var typeName = schemaRef.Reference.Id!.Split('/').Last().Pascalize().ToSafeIdentifier();
            // Optionally resolve and generate the referenced schema if needed
            // var resolvedSchema = schemaRef.ResolveReference(/* document context */);
            // if (resolvedSchema != null)
            //     GenerateModel(typeName, resolvedSchema);
            
            type = $"global::{config.Namespace}.{typeName}";
        }
        // Prioritize format over type - when format indicates a numeric type, use it
        // This handles cases like "type": ["integer", "string"] with "format": "int32"
        // Check this BEFORE schema.Type check since Type might be null for multi-type schemas
        else if (IsNumericFormat(schema.Format))
        {
            type = GetNumberType(schema.Format);
        }
        else if (OpenApiCompat.IsMixedTypeWithString(schema))
        {
            type = "string";
        }
        else if (schema.Type != null)
        {
            if (schema.Type.Value.HasFlag(JsonSchemaType.Integer))
            {
                type = GetNumberType(schema.Format);
            }
            else if (schema.Type.Value.HasFlag(JsonSchemaType.Number))
            {
                type = GetNumberType(schema.Format);
            }
            else if (schema.Type.Value.HasFlag(JsonSchemaType.Boolean))
            {
                type = "bool";
            }
            else if (schema.Type.Value.HasFlag(JsonSchemaType.Array) && schema.Items != null)
            {
                var listType = GetSchemaType(schema.Items);
                if (listType != null)
                    type = $"global::System.Collections.Generic.List<{listType}>";
            }
            else if (schema.Type.Value.HasFlag(JsonSchemaType.String))
            {
                type = GetStringType(schema);
            }
            else if (schema.Type.Value.HasFlag(JsonSchemaType.Object))
            {
                if (schema.AdditionalProperties == null)
                {
                    // Object with no additional properties and no title - might be inline definition
                    type = "object";
                }
                else
                {
                    var dictionaryValueType = GetSchemaType(schema.AdditionalProperties);
                    if (dictionaryValueType != null)
                        type = $"global::System.Collections.Generic.Dictionary<string, {dictionaryValueType}>";
                }
            }
            else
            {
                type = "object";
            }
        }
        else if (schema.AllOf?.Count == 1)
        {
            type = GetSchemaType(schema.AllOf[0]);
        }
        else if (schema.OneOf is { Count: > 0 })
        {
            // Filter out null types and get the first non-null schema
            var nonNullSchema = schema.OneOf
                .Where(s => s is OpenApiSchemaReference || (s.Type?.HasFlag(JsonSchemaType.Null) != true))
                .FirstOrDefault();
            if (nonNullSchema != null)
                type = GetSchemaType(nonNullSchema);
        }
        else if (schema.AnyOf is { Count: > 0 })
        {
            // Filter out null types and get the first non-null schema
            var nonNullSchema = schema.AnyOf
                .Where(s => s is OpenApiSchemaReference || (s.Type?.HasFlag(JsonSchemaType.Null) != true))
                .FirstOrDefault();
            if (nonNullSchema != null)
                type = GetSchemaType(nonNullSchema);
        }

        return type;
    }
    
    static bool IsNumericFormat(string? format)
        => format is "int32" or "int64" or "float" or "double" or "decimal";

    static string GetStringType(IOpenApiSchema schema)
    {
        // Handle TimeSpan patterns (with or without optional negative sign)
        if (schema.Pattern?.Equals("^-(\\d+\\.)?\\d{2}:\\d{2}:\\d{2}(\\.\\d{1,7})?$") ?? false)
            return "global::System.TimeSpan";
        
        if (schema.Pattern?.Equals("^-?(\\d+\\.)?\\d{2}:\\d{2}:\\d{2}(\\.\\d{1,7})?$") ?? false)
            return "global::System.TimeSpan";

        return schema.Format switch
        {
            "date-time" => "global::System.DateTimeOffset",
            "uuid" => "global::System.Guid",
            "date" => "global::System.DateOnly",
            "time" => "global::System.TimeOnly",
            "date-span" => "global::System.TimeSpan",
            "byte" or "binary" => "byte[]",
            _ => "string"
        };
    }

    static string GetNumberType(string? format) => format switch
    {
        "int32" => "int",
        "int64" => "long",
        "float" => "float",
        "decimal" => "decimal",
        _ => "double"
    };

    string GetFileName(string typeName)
    {
        // Sanitize namespace to be file-system safe
        var sanitizedNamespace = config.Namespace.Replace("<", "_").Replace(">", "_");
        return $"{sanitizedNamespace}.{typeName}.g.cs";
    }

    static bool IsValueType(string typeName)
        => typeName is "bool" or "int" or "long" or "float" or "double" or "decimal"
            || typeName.StartsWith("global::System.Guid")
            || typeName.StartsWith("global::System.DateTime")
            || typeName.StartsWith("global::System.DateTimeOffset")
            || typeName.StartsWith("global::System.DateOnly")
            || typeName.StartsWith("global::System.TimeOnly")
            || typeName.StartsWith("global::System.TimeSpan");
}