using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Shiny.Mediator.Tests.SourceGeneration;


/// <summary>
/// <c>IgnoreUnknownValues="true"</c>, known values: the generated {Enum}Json helpers read every spelling of a member themselves -
/// a name for a numeric enum (any casing, flag combinations), a number or another casing for a string enum - without reflection
/// and without asking the options, and the enums carry no <c>[JsonConverter]</c>. Unknown values:
/// <see cref="OpenApiIgnoreUnknownValuesTests"/>. DefaultEnumsApi is the same document without the option.
/// </summary>
public class OpenApiTolerantEnumTests
{
    delegate T Reader<T>(ref Utf8JsonReader reader, JsonSerializerOptions options);


    static IJsonTypeInfoResolver GeneratedResolver()
        => (IJsonTypeInfoResolver)typeof(TolerantEnumsApi.OrderData).Assembly
            .GetType("TolerantEnumsApi.TolerantEnumsApiJsonResolver", throwOnError: true)!
            .GetField("Instance", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .GetValue(null)!;

    // the generated resolver only, as in an app without reflection, and the reflection path
    static IEnumerable<JsonSerializerOptions> Options() => [new() { TypeInfoResolver = GeneratedResolver() }, JsonSerializerOptions.Default];


    [Theory]
    [InlineData("\"Closed\"", TolerantEnumsApi.OrderStatus.Closed)]
    [InlineData("\"closed\"", TolerantEnumsApi.OrderStatus.Closed)]
    [InlineData("\"VOIDED\"", TolerantEnumsApi.OrderStatus.Voided)]
    [InlineData("\"2\"", TolerantEnumsApi.OrderStatus.Closed)]
    [InlineData("1", TolerantEnumsApi.OrderStatus.Open)]
    public void Numeric_Enums_Read_Names_And_Numbers(string status, TolerantEnumsApi.OrderStatus expected)
    {
        foreach (var options in Options())
            JsonSerializer.Deserialize<TolerantEnumsApi.OrderData>($$"""{"status":{{status}}}""", options)!.Status.ShouldBe(expected);
    }

    [Fact]
    public void Numeric_Enums_Read_Flag_Combinations_Unnamed_Values_And_Long_Members_By_Name()
    {
        foreach (var options in Options())
        {
            var read = JsonSerializer.Deserialize<TolerantEnumsApi.OrderData>("""{"status":1,"rights":"sell, cashbook","priority":"value20","code":"Big"}""", options)!;
            read.Rights.ShouldBe(TolerantEnumsApi.StaffRight.Sell | TolerantEnumsApi.StaffRight.Cashbook);
            read.Priority.ShouldBe(TolerantEnumsApi.Priority.Value20);
            read.Code.ShouldBe(TolerantEnumsApi.BigCode.Big);
        }
    }

    [Theory]
    [InlineData("\"OPEN\"", TolerantEnumsApi.ReturnState.open)]
    [InlineData("\"too many requests\"", TolerantEnumsApi.ReturnState.TooManyRequests)]
    [InlineData("\"TooManyRequests\"", TolerantEnumsApi.ReturnState.TooManyRequests)]
    [InlineData("\"CLASS\"", TolerantEnumsApi.ReturnState.Class)]
    [InlineData("0", TolerantEnumsApi.ReturnState.open)]
    [InlineData("1", TolerantEnumsApi.ReturnState.TooManyRequests)]
    public void String_Enums_Read_Other_Casings_Member_Names_And_Numbers(string state, TolerantEnumsApi.ReturnState expected)
    {
        foreach (var options in Options())
        {
            var read = JsonSerializer.Deserialize<TolerantEnumsApi.OrderData>($$"""{"status":1,"returnState":{{state}},"states":[{{state}}],"channel":"TAKEAWAY"}""", options)!;
            read.ReturnState.ShouldBe(expected);
            read.States.ShouldBe([expected]);
            read.Channel.ShouldBe(TolerantEnumsApi.OrderDataChannel.takeAway);
        }
    }

    [Theory]
    [InlineData("""{"status":true}""")]
    [InlineData("""{"status":1,"returnState":{"name":"open"}}""")]
    [InlineData("""{"status":1,"states":"open"}""")]
    [InlineData("""{"status":1,"states":[null]}""")]
    public void Other_Tokens_Still_Fail(string json)
    {
        foreach (var options in Options())
            Should.Throw<JsonException>(() => JsonSerializer.Deserialize<TolerantEnumsApi.OrderData>(json, options));
    }

    [Theory]
    [InlineData(typeof(TolerantEnumsApi.OrderStatus), typeof(DefaultEnumsApi.OrderStatus))]
    [InlineData(typeof(TolerantEnumsApi.ReturnState), typeof(DefaultEnumsApi.ReturnState))]
    [InlineData(typeof(TolerantEnumsApi.StaffRight), typeof(DefaultEnumsApi.StaffRight))]
    public void Enums_Carry_No_Converter_Attribute(Type tolerant, Type byDefault)
    {
        // NativeAOT would keep the attribute's converter for every enum
        tolerant.IsDefined(typeof(JsonConverterAttribute), false).ShouldBeFalse();
        byDefault.IsDefined(typeof(JsonConverterAttribute), false).ShouldBeTrue();
        tolerant.IsDefined(typeof(FlagsAttribute), false).ShouldBe(byDefault.IsDefined(typeof(FlagsAttribute), false));
    }

    [Fact]
    public void Members_Need_No_Resolver_Entry()
    {
        var resolver = GeneratedResolver();
        var options = new JsonSerializerOptions();

        foreach (var type in new[] { typeof(TolerantEnumsApi.ReturnState), typeof(TolerantEnumsApi.ReturnState?), typeof(List<TolerantEnumsApi.ReturnState>), typeof(TolerantEnumsApi.BigCode) })
            resolver.GetTypeInfo(type, options).ShouldBeNull(type.ToString());

        // a response of getOrderStatus: the handler reads it through the options
        resolver.GetTypeInfo(typeof(TolerantEnumsApi.OrderStatus), options).ShouldNotBeNull();
    }

    [Fact]
    public void Helpers_Never_Ask_The_Options()
    {
        var options = new JsonSerializerOptions { TypeInfoResolver = new RefusingResolver() };

        Read("\"closed\"", TolerantEnumsApi.OrderStatusJson.Read, options).ShouldBe(TolerantEnumsApi.OrderStatus.Closed);
        Read("0", TolerantEnumsApi.ReturnStateJson.Read, options).ShouldBe(TolerantEnumsApi.ReturnState.open);
    }

    [Fact]
    public void Writing_Stays_The_Wire_Format()
    {
        Check(Enum.GetValues<TolerantEnumsApi.ReturnState>().Append((TolerantEnumsApi.ReturnState)42), x => (DefaultEnumsApi.ReturnState)x, TolerantEnumsApi.ReturnStateJson.Write, TolerantEnumsApi.ReturnStateJson.Read);
        Check(Enum.GetValues<TolerantEnumsApi.OrderStatus>().Append((TolerantEnumsApi.OrderStatus)99), x => (DefaultEnumsApi.OrderStatus)x, TolerantEnumsApi.OrderStatusJson.Write, TolerantEnumsApi.OrderStatusJson.Read);
        Check(Enum.GetValues<TolerantEnumsApi.StaffRight>().Append((TolerantEnumsApi.StaffRight)7), x => (DefaultEnumsApi.StaffRight)x, TolerantEnumsApi.StaffRightJson.Write, TolerantEnumsApi.StaffRightJson.Read);
        Check(Enum.GetValues<TolerantEnumsApi.BigCode>(), x => (DefaultEnumsApi.BigCode)x, TolerantEnumsApi.BigCodeJson.Write, TolerantEnumsApi.BigCodeJson.Read);

        static void Check<T, TDefault>(IEnumerable<T> values, Func<T, TDefault> sameByDefault, Action<Utf8JsonWriter, T> write, Reader<T> read) where T : struct, Enum
        {
            foreach (var value in values)
            {
                // what System.Text.Json writes for the enum generated without the option, through its [JsonConverter]
                var expected = JsonSerializer.Serialize(sameByDefault(value));

                using var stream = new MemoryStream();
                using (var writer = new Utf8JsonWriter(stream))
                    write(writer, value);
                Encoding.UTF8.GetString(stream.ToArray()).ShouldBe(expected);
                Read(expected, read, JsonSerializerOptions.Default).ShouldBe(value);
            }
        }
    }

    [Fact]
    public void A_Response_Enum_Reads_Like_A_Member()
    {
        // getOrderStatus answers with the bare enum: the resolver entry reads through the same helper
        var options = new JsonSerializerOptions { TypeInfoResolver = GeneratedResolver() };
        var info = (JsonTypeInfo<TolerantEnumsApi.OrderStatus>)options.GetTypeInfo(typeof(TolerantEnumsApi.OrderStatus));
        var nullable = (JsonTypeInfo<TolerantEnumsApi.OrderStatus?>)options.GetTypeInfo(typeof(TolerantEnumsApi.OrderStatus?));

        JsonSerializer.Deserialize("\"voided\"", info).ShouldBe(TolerantEnumsApi.OrderStatus.Voided);
        JsonSerializer.Deserialize("3", info).ShouldBe(TolerantEnumsApi.OrderStatus.Voided);
        JsonSerializer.Deserialize("null", nullable).ShouldBeNull();
        JsonSerializer.Deserialize("\"closed\"", nullable).ShouldBe(TolerantEnumsApi.OrderStatus.Closed);
        JsonSerializer.Serialize(TolerantEnumsApi.OrderStatus.Closed, info).ShouldBe("2");
    }


    static T Read<T>(string json, Reader<T> read, JsonSerializerOptions options)
    {
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(json));
        reader.Read();
        return read(ref reader, options);
    }

    sealed class RefusingResolver : IJsonTypeInfoResolver
    {
        public JsonTypeInfo GetTypeInfo(Type type, JsonSerializerOptions options)
            => throw new InvalidOperationException($"asked the options for {type}");
    }
}
