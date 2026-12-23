using System;
using System.Collections.Generic;
using System.Text;

namespace Shiny.Mediator.SourceGenerators;


/// <summary>
/// Enums of an OpenAPI client with <see cref="MediatorHttpItemConfig.IgnoreUnknownValues"/>: everything the option adds to the
/// generated code, kept apart from the generators it plugs into. Each enum gets a static <c>{Enum}Json</c> helper that the
/// per-type converters call for members typed <c>E</c>, <c>E?</c> and <c>List&lt;E&gt;</c>.
/// <list type="bullet">
/// <item>It writes the wire format of the document - the declared strings, or integers - and reads any spelling: the wire and
/// member names in any casing, flag combinations and integers.</item>
/// <item>A string or number the document does not declare, a value of a newer server, reads as absent: <c>default</c> for
/// <c>E</c>, <c>null</c> for <c>E?</c>, left out of a <c>List&lt;E&gt;</c>. Numeric enums keep every integer. Other tokens
/// (object, array, bool) still fail: they are a broken contract, not a newer one.</item>
/// <item>It never asks the options, so no reflection is involved, a resolver entry built on it cannot call back into itself,
/// and System.Text.Json's generic converter and metadata types are not instantiated per enum (AOT/ReadyToRun compile them
/// separately for each value type).</item>
/// </list>
/// </summary>
static class OpenApiEnumJson
{
    /// <summary>The <c>{Enum}Json</c> helper of one enum.</summary>
    /// <param name="wireNames">members of a string enum with their wire value, null for a numeric enum</param>
    public static void AppendHelper(StringBuilder sb, string accessor, string namespaceName, string enumName, string underlyingType, List<(string Member, string Wire)>? wireNames)
    {
        var typeRef = $"global::{namespaceName}.{enumName}";
        const string reader = "ref global::System.Text.Json.Utf8JsonReader reader, global::System.Text.Json.JsonSerializerOptions options";

        sb.AppendLine();
        sb.AppendLine("/// <summary>Reads and writes the wire values of <see cref=\"" + enumName + "\"/> for the generated JSON converters.</summary>");
        sb.AppendLine("[global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
        sb.AppendLine(Constants.GeneratedCodeAttributeString);
        sb.AppendLine($"{accessor} static class {enumName}Json");
        sb.AppendLine("{");
        sb.AppendLine($"    public static void Write(global::System.Text.Json.Utf8JsonWriter writer, {typeRef} value)");
        sb.AppendLine("    {");
        if (wireNames != null)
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
        if (wireNames != null)
        {
            foreach (var (member, wire) in wireNames)
                sb.AppendLine($"            if (reader.ValueTextEquals(\"{Escape(wire)}\")) {{ value = {typeRef}.{member}; return true; }}");
            sb.AppendLine();
            sb.AppendLine("            // the wire names and member names in any casing");
            sb.AppendLine("            var text = reader.GetString();");
            foreach (var (member, wire) in wireNames)
                sb.AppendLine($"            if (string.Equals(text, \"{Escape(wire)}\", global::System.StringComparison.OrdinalIgnoreCase)) {{ value = {typeRef}.{member}; return true; }}");
            sb.AppendLine($"            if (global::System.Enum.TryParse(typeof({typeRef}), text, true, out var named)) {{ value = ({typeRef})named; return true; }}");
        }
        else
        {
            sb.AppendLine("            // a member name in any casing, flag combinations included");
            sb.AppendLine($"            if (global::System.Enum.TryParse(typeof({typeRef}), reader.GetString(), true, out var named)) {{ value = ({typeRef})named; return true; }}");
        }
        sb.AppendLine("            value = default;");
        sb.AppendLine("            return false;");
        sb.AppendLine("        }");
        sb.AppendLine("        if (reader.TokenType == global::System.Text.Json.JsonTokenType.Number)");
        sb.AppendLine("        {");
        if (wireNames != null)
            sb.AppendLine("            // an integer, as JsonStringEnumConverter reads it");
        sb.AppendLine($"            if (reader.{(underlyingType == "long" ? "TryGetInt64" : "TryGetInt32")}(out var number)) {{ value = ({typeRef})number; return true; }}");
        sb.AppendLine("            value = default;");
        sb.AppendLine("            return false;");
        sb.AppendLine("        }");
        sb.AppendLine($"        throw new global::System.Text.Json.JsonException(\"The JSON value could not be converted to {namespaceName}.{enumName}.\");");
        sb.AppendLine("    }");
        sb.AppendLine("}");
    }


    /// <summary>
    /// The resolver's entries for an enum that generated code still asks the options for (a body, a response, a member shape
    /// other than E, E? and List&lt;E&gt;): through the helper too, so it reads exactly like a member.
    /// </summary>
    public static void AppendResolverEntry(StringBuilder sb, string typeRef)
    {
        sb.AppendLine($"        if (type == typeof({typeRef}))");
        sb.AppendLine($"            return JsonMetadataServices.CreateValueInfo<{typeRef}>(options, new HelperEnumConverter<{typeRef}>({typeRef}Json.Read, {typeRef}Json.Write));");
        sb.AppendLine($"        if (type == typeof({typeRef}?))");
        sb.AppendLine($"            return JsonMetadataServices.CreateValueInfo<{typeRef}?>(options, new HelperNullableEnumConverter<{typeRef}>({typeRef}Json.ReadOrNull, {typeRef}Json.Write));");
    }


    /// <summary>The converters <see cref="AppendResolverEntry"/> uses, nested in the resolver.</summary>
    public static void AppendResolverConverters(StringBuilder sb)
    {
        sb.AppendLine();
        sb.AppendLine("    delegate T EnumReader<T>(ref global::System.Text.Json.Utf8JsonReader reader, JsonSerializerOptions options);");
        AppendResolverConverter(sb, "HelperEnumConverter", "T", "this.read(ref reader, options)", "this.write(writer, value)");
        // E? through ReadOrNull: an unknown value is null, not default
        AppendResolverConverter(
            sb,
            "HelperNullableEnumConverter",
            "T?",
            "reader.TokenType == global::System.Text.Json.JsonTokenType.Null ? null : this.read(ref reader, options)",
            "{ if (value is null) writer.WriteNullValue(); else this.write(writer, value.Value); }"
        );
    }

    static void AppendResolverConverter(StringBuilder sb, string name, string type, string read, string write)
    {
        sb.AppendLine();
        sb.AppendLine($"    sealed class {name}<T> : global::System.Text.Json.Serialization.JsonConverter<{type}> where T : struct, System.Enum");
        sb.AppendLine("    {");
        sb.AppendLine($"        readonly EnumReader<{type}> read;");
        sb.AppendLine("        readonly Action<global::System.Text.Json.Utf8JsonWriter, T> write;");
        sb.AppendLine();
        sb.AppendLine($"        public {name}(EnumReader<{type}> read, Action<global::System.Text.Json.Utf8JsonWriter, T> write)");
        sb.AppendLine("        {");
        sb.AppendLine("            this.read = read;");
        sb.AppendLine("            this.write = write;");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine($"        public override {type} Read(ref global::System.Text.Json.Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)");
        sb.AppendLine($"            => {read};");
        sb.AppendLine();
        sb.AppendLine($"        public override void Write(global::System.Text.Json.Utf8JsonWriter writer, {type} value, JsonSerializerOptions options)");
        sb.AppendLine(write.StartsWith("{", StringComparison.Ordinal) ? $"        {write}" : $"            => {write};");
        sb.AppendLine("    }");
    }


    /// <summary>
    /// A member typed as a generated enum: <c>E</c>, <c>E?</c> (<see cref="IsNullable"/>) or <c>List&lt;E&gt;</c>
    /// (<see cref="ListElement"/>). <see cref="Helper"/> is the qualified name of its <c>{Enum}Json</c>.
    /// </summary>
    public sealed class Member
    {
        Member(string helper, bool isNullable, string? listElement)
        {
            this.Helper = helper;
            this.IsNullable = isNullable;
            this.ListElement = listElement;
        }

        public string Helper { get; }
        public bool IsNullable { get; }
        public string? ListElement { get; }


        /// <summary>Null for any other member. <paramref name="enumHelper"/> names the helper of an enum type, null for no such enum.</summary>
        public static Member? For(string typeName, Func<string, string?>? enumHelper)
        {
            if (enumHelper == null)
                return null;

            // the enums are not part of the compilation the converter is generated from, so the type is matched by name
            var nullable = typeName.EndsWith("?", StringComparison.Ordinal);
            var type = nullable ? typeName.Substring(0, typeName.Length - 1) : typeName;
            if (enumHelper(type) is { } helper)
                return new Member(helper, nullable, null);

            const string list = "global::System.Collections.Generic.List<";
            if (!nullable && type.StartsWith(list, StringComparison.Ordinal) && type.EndsWith(">", StringComparison.Ordinal))
            {
                var element = type.Substring(list.Length, type.Length - list.Length - 1);
                if (enumHelper(element) is { } elementHelper)
                    return new Member(elementHelper, true, element);
            }
            return null;
        }


        public void AppendWrite(StringBuilder sb, string propertyName, string jsonName, bool omitWhenNull)
        {
            var value = $"value.{propertyName}";
            var statements = this.ListElement == null
                ? new[] { $"{this.Helper}.Write(writer, {value}{(this.IsNullable ? ".Value" : "")});" }
                : new[]
                {
                    "writer.WriteStartArray();",
                    $"foreach (var __item in {value})",
                    $"    {this.Helper}.Write(writer, __item);",
                    "writer.WriteEndArray();"
                };

            if (this.IsNullable && omitWhenNull)
            {
                sb.AppendLine($"        if ({value} != null)");
                sb.AppendLine("        {");
                sb.AppendLine($"            writer.WritePropertyName(\"{jsonName}\");");
                foreach (var statement in statements)
                    sb.AppendLine($"            {statement}");
                sb.AppendLine("        }");
                return;
            }

            sb.AppendLine($"        writer.WritePropertyName(\"{jsonName}\");");
            if (!this.IsNullable)
            {
                foreach (var statement in statements)
                    sb.AppendLine($"        {statement}");
                return;
            }

            sb.AppendLine($"        if ({value} == null)");
            sb.AppendLine("            writer.WriteNullValue();");
            sb.AppendLine("        else");
            sb.AppendLine("        {");
            foreach (var statement in statements)
                sb.AppendLine($"            {statement}");
            sb.AppendLine("        }");
        }


        public void AppendRead(StringBuilder sb, string target)
        {
            sb.AppendLine("                    if (reader.TokenType != JsonTokenType.Null)");
            if (this.ListElement == null)
            {
                sb.AppendLine($"                        {target} = {this.Helper}.{(this.IsNullable ? "ReadOrNull" : "Read")}(ref reader, options);");
                return;
            }

            sb.AppendLine("                    {");
            sb.AppendLine("                        if (reader.TokenType != JsonTokenType.StartArray)");
            sb.AppendLine("                            throw new JsonException(\"Expected StartArray token\");");
            sb.AppendLine($"                        var __items = new global::System.Collections.Generic.List<{this.ListElement}>();");
            sb.AppendLine("                        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)");
            sb.AppendLine($"                            if ({this.Helper}.TryRead(ref reader, options, out var __item))");
            sb.AppendLine("                                __items.Add(__item);");
            sb.AppendLine($"                        {target} = __items;");
            sb.AppendLine("                    }");
        }
    }


    static string Escape(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"");
}
