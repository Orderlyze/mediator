using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using ManyModelsApi;
using Resolver = ManyModelsApi.ManyModelsApiJsonResolver;

namespace Shiny.Mediator.Tests.SourceGeneration;


/// <summary>
/// A client with more models and requests than one generated method takes (many-models.json). Mono resolves everything a method names when
/// it first runs, so the resolver finds the group of a model by its name in the browser; everywhere else it asks the groups in order. Both
/// ways have to know the same types, and the browser's cannot be reached from here through GetTypeInfo.
/// </summary>
public class OpenApiManyModelsTests
{
    static readonly Type[] Models = typeof(Resolver).Assembly
        .GetTypes()
        .Where(x => x.Namespace == "ManyModelsApi" && x.Name.StartsWith("Model") && !x.Name.EndsWith("JsonConverter"))
        .ToArray();


    [Fact]
    public void Every_model_and_its_collections_are_found_by_name_and_in_order()
    {
        Models.Length.ShouldBe(40);
        foreach (var type in Models.SelectMany(x => new[] { x, typeof(List<>).MakeGenericType(x), x.MakeArrayType() }))
        {
            var options = new JsonSerializerOptions { TypeInfoResolver = Resolver.Instance };
            Resolver.ModelInOrder(type, options).ShouldNotBeNull(type.ToString()).Type.ShouldBe(type);
            Resolver.ModelByName(type, options).ShouldNotBeNull(type.ToString()).Type.ShouldBe(type);
        }
    }


    [Theory]
    [InlineData(typeof(string))]
    [InlineData(typeof(List<string>))]
    [InlineData(typeof(Guid?))]
    [InlineData(typeof(Kind))]
    [InlineData(typeof(Kind?))]
    [InlineData(typeof(Dictionary<string, Model00>))]
    [InlineData(typeof(List<List<Model00>>))]
    [InlineData(typeof(OpenApiManyModelsTests))]
    public void What_is_no_model_is_found_in_neither_way(Type type)
    {
        var options = new JsonSerializerOptions { TypeInfoResolver = Resolver.Instance };
        Resolver.ModelInOrder(type, options).ShouldBeNull();
        Resolver.ModelByName(type, options).ShouldBeNull();
    }


    [Fact]
    public void Models_scalars_enums_and_dictionaries_roundtrip_through_the_resolver_alone()
    {
        var options = new JsonSerializerOptions { TypeInfoResolver = Resolver.Instance };
        var info = (JsonTypeInfo<List<Model39>>)options.GetTypeInfo(typeof(List<Model39>));
        var id = Guid.NewGuid();
        List<Model39> value =
        [
            new()
            {
                Id = id,
                Kind = Kind.B,
                Previous = new Model38 { Previous = new Model37 { Id = id } },
                ByName = new() { ["x"] = new Model00 { Id = id } }
            }
        ];

        var read = JsonSerializer.Deserialize(JsonSerializer.Serialize(value, info), info)!.ShouldHaveSingleItem();
        read.Id.ShouldBe(id);
        read.Kind.ShouldBe(Kind.B);
        read.Previous!.Previous!.Id.ShouldBe(id);
        read.ByName!["x"].Id.ShouldBe(id);
    }


    [Fact]
    public async Task Every_request_reaches_its_own_handler()
    {
        var requests = typeof(Resolver).Assembly
            .GetTypes()
            .Where(x => x.Namespace == "ManyModelsApi" && x.Name.EndsWith("HttpRequest"))
            .OrderBy(x => x.Name)
            .ToList();
        requests.Count.ShouldBe(20);

        foreach (var request in requests)
        {
            var result = request.GetInterfaces().Single(x => x.IsGenericType && x.GetGenericTypeDefinition() == typeof(IRequest<>)).GetGenericArguments()[0];
            await (Task)typeof(OpenApiManyModelsTests)
                .GetMethod(nameof(SendAsync), BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(request, result)
                .Invoke(null, null)!;
        }
    }

    static async Task SendAsync<TRequest, TResult>() where TRequest : IRequest<TResult>, new() where TResult : class, new()
    {
        var expected = new TResult();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddConfiguration();
        services.AddSingleton<IRequestHandler<TRequest, TResult>>(new FixedHandler<TRequest, TResult>(expected));
        services.AddShinyMediator(x => x.AddGeneratedOpenApiClient(), includeStandardMiddleware: false);
        var mediator = services.BuildServiceProvider().GetRequiredService<IMediator>();

        (await mediator.Request(new TRequest())).Result.ShouldBeSameAs(expected);
        // through a covariant result: the same task has to be unwrapped by the group of its request
        IRequest<object> covariant = (IRequest<object>)(object)new TRequest();
        (await mediator.Request(covariant)).Result.ShouldBeSameAs(expected);
    }

    sealed class FixedHandler<TRequest, TResult>(TResult result) : IRequestHandler<TRequest, TResult> where TRequest : IRequest<TResult>
    {
        public Task<TResult> Handle(TRequest request, IMediatorContext context, CancellationToken cancellationToken) => Task.FromResult(result);
    }
}
