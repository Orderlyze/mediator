using Microsoft.Extensions.Configuration;
using Shiny.Mediator.Caching.Infrastructure;
using Shiny.Mediator.Infrastructure;

namespace Shiny.Mediator.Tests;


/// <summary>
/// Which requests share one chain (<see cref="SharedRequestChain"/>) and which keep their own. That both do the same is up to
/// <see cref="RequestChainTests"/>.
/// </summary>
public class SharedRequestChainTests
{
    [Fact]
    public async Task Requests_of_all_contracts_run_through_the_same_middlewares()
    {
        var services = Build(out var seen);
        (await Request(services, new SharedTextRequest("a"))).ShouldBe("text a");
        (await Request(services, new SharedListRequest())).ShouldBe([1, 2]);
        (await Request(services, new SharedTextRequest("b"))).ShouldBe("text b");

        seen.Select(x => x.Contract).ShouldBe([typeof(IRequest<object>), typeof(IRequest<object>), typeof(IRequest<object>)]);
        seen.Select(x => x.Message).ShouldBe([typeof(SharedTextRequest), typeof(SharedListRequest), typeof(SharedTextRequest)]);
        seen.Select(x => x.Middleware).Distinct().Count().ShouldBe(1);
    }


    [Fact]
    public async Task What_a_caller_gets_is_a_task_of_the_result()
    {
        var mediator = Build(out _).GetRequiredService<IMediator>();
        Task<(IMediatorContext Context, string Result)>[] tasks = [mediator.Request(new SharedTextRequest("a")), mediator.Request(new SharedTextRequest("b"))];
        (await Task.WhenAll(tasks)).Select(x => x.Result).ShouldBe(["text a", "text b"]);
    }


    [Fact]
    public async Task A_result_asked_for_through_its_base_comes_back()
    {
        IRequest<IEnumerable<int>> request = new SharedListRequest();
        (await Request(Build(out _), request)).ShouldBe([1, 2]);
    }


    [Fact]
    public async Task A_request_inside_a_handler_shares_the_chain_too()
    {
        var services = Build(out var seen);
        (await Request(services, new SharedOuterRequest())).ShouldBe("outer text inner");
        seen.Select(x => x.Contract).Distinct().ShouldBe([typeof(IRequest<object>)]);
        seen.Count.ShouldBe(2);
    }


    [Fact]
    public async Task A_failing_handler_reaches_the_caller()
        => (await Should.ThrowAsync<InvalidOperationException>(Request(Build(out _), new SharedTextRequest("fail")))).Message.ShouldBe("failed");


    [Fact]
    public async Task A_value_type_result_keeps_its_own_chain()
    {
        var services = Build(out var seen);
        (await Request(services, new SharedNumberRequest())).ShouldBe(42);
        seen.ShouldHaveSingleItem().Contract.ShouldBe(typeof(SharedNumberRequest));
    }


    [Fact]
    public async Task A_request_with_a_middleware_of_its_own_keeps_its_own_chain()
    {
        var services = Build(out var seen, x => x.AddSingleton<IRequestMiddleware<SharedTextRequest, string>, SharedOnlyTextMiddleware>());
        (await Request(services, new SharedTextRequest("a"))).ShouldBe("only text a");
        (await Request(services, new SharedListRequest())).ShouldBe([1, 2]);
        seen.Select(x => x.Contract).ShouldBe([typeof(SharedTextRequest), typeof(IRequest<object>)]);
    }


    [Fact]
    public async Task A_contract_can_be_kept_out()
    {
        var services = Build(out var seen, own: typeof(SharedTextRequest));
        (await Request(services, new SharedTextRequest("a"))).ShouldBe("text a");
        seen.ShouldHaveSingleItem().Contract.ShouldBe(typeof(SharedTextRequest));
    }


    [Fact]
    public async Task A_request_handled_as_its_base_keeps_the_chain_of_its_contract()
    {
        var services = Build(out var seen);
        (await Request(services, new SharedDerivedRequest())).ShouldBe("text derived");
        seen.ShouldHaveSingleItem().Contract.ShouldBe(typeof(SharedTextRequest));
    }


    [Fact]
    public async Task A_cached_request_keeps_its_own_chain()
    {
        var services = Build(
            out var seen,
            x => x
                .AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection([new($"Mediator:Cache:{typeof(SharedTextRequest).FullName}:AbsoluteExpirationSeconds", "60")]).Build())
                .AddSingleton<ICacheService, SharedCache>()
                .AddScoped(typeof(IRequestMiddleware<,>), typeof(CachingRequestMiddleware<,>)),
            typeof(CachingRequestMiddleware<,>)
        );
        (await Request(services, new SharedTextRequest("a"))).ShouldBe("text a");
        (await Request(services, new SharedListRequest())).ShouldBe([1, 2]);

        seen.Select(x => x.Contract).ShouldBe([typeof(SharedTextRequest), typeof(IRequest<object>)]);
        services.GetRequiredService<ICacheService>().ShouldBeOfType<SharedCache>().Types.ShouldBe([typeof(string)]);
    }


    [Fact]
    public async Task An_unlisted_middleware_switches_the_shared_chain_off()
    {
        var services = Registrations(out var seen);
        services.AddScoped(typeof(IRequestMiddleware<,>), typeof(ChainPlain<,>));
        services.AddSingleton<List<string>>();
        services.AddSharedRequestChain([typeof(SharedSeenMiddleware<,>)]).ShouldBe([typeof(ChainPlain<,>)]);

        (await Request(services.BuildServiceProvider(), new SharedTextRequest("a"))).ShouldBe("text a");
        seen.ShouldHaveSingleItem().Contract.ShouldBe(typeof(SharedTextRequest));
    }


    static async Task<TResult> Request<TResult>(IServiceProvider services, IRequest<TResult> request)
        => (await services.GetRequiredService<IMediator>().Request(request)).Result;


    static IServiceProvider Build(out List<(Type Contract, Type Message, object Middleware)> seen, Action<IServiceCollection>? more = null, Type? middleware = null, Type? own = null)
    {
        var services = Registrations(out seen);
        more?.Invoke(services);
        Type[] middlewares = middleware is null ? [typeof(SharedSeenMiddleware<,>)] : [typeof(SharedSeenMiddleware<,>), middleware];
        services.AddSharedRequestChain(middlewares, own is null ? [] : [own]).ShouldBeEmpty();
        return services.BuildServiceProvider();
    }


    static ServiceCollection Registrations(out List<(Type Contract, Type Message, object Middleware)> seen)
    {
        seen = [];
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddConfiguration();
        services.AddShinyMediator(x => x.AddMediatorRegistry(), includeStandardMiddleware: false);
        services.AddSingleton(seen);
        services.AddScoped(typeof(IRequestMiddleware<,>), typeof(SharedSeenMiddleware<,>));
        return services;
    }


    sealed class SharedCache : ICacheService
    {
        public List<Type> Types { get; } = [];

        public async Task<CacheEntry<T>?> GetOrCreate<T>(string key, Func<Task<T>> factory, CacheItemConfig? config = null, CancellationToken cancellationToken = default)
        {
            this.Types.Add(typeof(T));
            return new CacheEntry<T>(key, await factory(), DateTimeOffset.UtcNow);
        }

        public Task<CacheEntry<T>> Set<T>(string key, T value, CacheItemConfig? config = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<CacheEntry<T>?> Get<T>(string key, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task Remove(string requestKey, bool partialMatch = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Clear(CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}


public record SharedTextRequest(string Text) : IRequest<string>;

public record SharedDerivedRequest() : SharedTextRequest("derived");

public record SharedListRequest : IRequest<List<int>>;

public record SharedNumberRequest : IRequest<int>;

public record SharedOuterRequest : IRequest<string>;


[MediatorSingleton]
public class SharedTextHandler : IRequestHandler<SharedTextRequest, string>
{
    public Task<string> Handle(SharedTextRequest request, IMediatorContext context, CancellationToken cancellationToken)
        => request.Text == "fail" ? throw new InvalidOperationException("failed") : Task.FromResult("text " + request.Text);
}

[MediatorSingleton]
public class SharedListHandler : IRequestHandler<SharedListRequest, List<int>>
{
    public async Task<List<int>> Handle(SharedListRequest request, IMediatorContext context, CancellationToken cancellationToken)
    {
        await Task.Yield();
        return [1, 2];
    }
}

[MediatorSingleton]
public class SharedNumberHandler : IRequestHandler<SharedNumberRequest, int>
{
    public Task<int> Handle(SharedNumberRequest request, IMediatorContext context, CancellationToken cancellationToken) => Task.FromResult(42);
}

[MediatorSingleton]
public class SharedOuterHandler : IRequestHandler<SharedOuterRequest, string>
{
    public async Task<string> Handle(SharedOuterRequest request, IMediatorContext context, CancellationToken cancellationToken)
        => "outer " + await context.Request(new SharedTextRequest("inner"), cancellationToken);
}


public class SharedSeenMiddleware<TRequest, TResult>(List<(Type Contract, Type Message, object Middleware)>? seen = null)
    : IRequestMiddleware<TRequest, TResult> where TRequest : IRequest<TResult>
{
    public async Task<TResult> Process(IMediatorContext context, RequestHandlerDelegate<TResult> next, CancellationToken cancellationToken)
    {
        seen?.Add((typeof(TRequest), context.Message.GetType(), this));
        return await next().ConfigureAwait(false);
    }
}

public class SharedOnlyTextMiddleware : IRequestMiddleware<SharedTextRequest, string>
{
    public async Task<string> Process(IMediatorContext context, RequestHandlerDelegate<string> next, CancellationToken cancellationToken)
        => "only " + await next();
}
