using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Shiny.Mediator.Infrastructure;
using Shiny.Mediator.Infrastructure.Impl;
using Shiny.Mediator.Tests.Mocks;

namespace Shiny.Mediator.Tests;


/// <summary>
/// The chain behind <c>RequestExecutor.Execute</c> closes as few generic methods per contract as possible. What it does is still what the
/// fallback (<see cref="RequestResultWrapper{TRequest,TResult}"/>, LINQ and an async state machine) does.
/// </summary>
public class RequestChainTests
{
    [Theory]
    [InlineData]
    [InlineData(typeof(ChainPlain<,>))]
    [InlineData(typeof(ChainLate<,>), typeof(ChainPlain<,>), typeof(ChainEarly<,>), typeof(ChainAsync<,>))]
    [InlineData(typeof(ChainAsync<,>), typeof(ChainLate<,>), typeof(ChainEarly<,>), typeof(ChainPlain<,>), typeof(ChainRetry<,>))]
    [InlineData(typeof(ChainRetry<,>), typeof(ChainLate<,>), typeof(ChainEarly<,>))]
    [InlineData(typeof(ChainPlain<,>), typeof(ChainShort<,>), typeof(ChainAsync<,>))]
    public async Task It_runs_like_the_fallback(params Type[] middlewares)
    {
        var expected = await Run(new LocalRequestExecutor(), middlewares);
        var actual = await Run(new DirectExecutor(), middlewares);
        var shared = await RunShared(middlewares);

        actual.Result.ShouldBe(expected.Result);
        actual.Trace.ShouldBe(expected.Trace);
        shared.Result.ShouldBe(expected.Result);
        shared.Trace.ShouldBe(expected.Trace);
    }


    [Fact]
    public async Task Middlewares_run_by_order_and_then_by_registration()
        => (await Run(new DirectExecutor(), typeof(ChainLate<,>), typeof(ChainAsync<,>), typeof(ChainEarly<,>), typeof(ChainPlain<,>)))
            .Trace.ShouldBe(["Early", "Async", "Plain", "Late", "Handler", "/Async"]);


    [Fact]
    public async Task A_middleware_may_call_next_again()
        => (await Run(new DirectExecutor(), typeof(ChainRetry<,>), typeof(ChainPlain<,>)))
            .Trace.ShouldBe(["Retry", "Plain", "Handler", "Plain", "Handler"]);


    [Theory, InlineData(false), InlineData(true)]
    public async Task Bypassed_middlewares_do_not_run(bool shared)
    {
        var (context, trace) = Context(shared, typeof(ChainPlain<,>), typeof(ChainAsync<,>));
        context.BypassMiddlewareEnabled = true;
        (await new DirectExecutor().Request(context, new ChainRequest(), CancellationToken.None)).ShouldBe("done");
        trace.ShouldBe(["Handler"]);
    }


    [Theory, InlineData(false), InlineData(true)]
    public async Task The_handler_gets_the_message_and_the_token_of_the_context(bool shared)
    {
        using var source = new CancellationTokenSource();
        var (context, _) = Context(shared, typeof(ChainAsync<,>));
        var request = new ChainRequest();
        await new DirectExecutor().Request(context, request, source.Token);

        var handler = context.MessageHandler.ShouldBeOfType<ChainHandler>();
        handler.Request.ShouldBeSameAs(request);
        handler.Token.ShouldBe(source.Token);
    }


    [Theory, InlineData(false), InlineData(true)]
    public async Task What_throws_before_the_first_await_ends_in_the_task(bool shared)
    {
        var (context, _) = Context(shared, typeof(ChainThrows<,>));
        var task = new DirectExecutor().Request(context, new ChainRequest(), CancellationToken.None);
        (await Should.ThrowAsync<InvalidOperationException>(task)).Message.ShouldBe("thrown");
        task.IsFaulted.ShouldBeTrue();
    }


    [Theory, InlineData(false), InlineData(true)]
    public async Task A_cancellation_before_the_first_await_ends_in_a_cancelled_task(bool shared)
    {
        var (context, _) = Context(shared, typeof(ChainCancels<,>));
        var task = new DirectExecutor().Request(context, new ChainRequest(), CancellationToken.None);
        await Should.ThrowAsync<OperationCanceledException>(task);
        task.IsCanceled.ShouldBeTrue();
    }


    [Fact]
    public async Task A_missing_handler_is_reported_through_the_task()
    {
        var context = new MockMediatorContext { ServiceScope = new ServiceCollection().BuildServiceProvider().CreateScope(), Message = new ChainRequest() };
        var task = new DirectExecutor().Request(context, new ChainRequest(), CancellationToken.None);
        (await Should.ThrowAsync<InvalidOperationException>(task)).Message.ShouldContain(nameof(ChainRequest));
    }


    [Theory, InlineData(false), InlineData(true)]
    public async Task A_value_changed_by_a_synchronous_middleware_stays_inside_the_request(bool shared)
    {
        var services = Services(shared, typeof(ChainFlows<,>));
        services.AddShinyMediator(includeStandardMiddleware: false);
        services.AddSingleton<IRequestExecutor, DirectExecutor>();
        ChainFlow.Value.Value = "outside";
        (await services.BuildServiceProvider().GetRequiredService<IMediator>().Request(new ChainRequest())).Result.ShouldBe("done");
        ChainFlow.Value.Value.ShouldBe("outside");
    }


    static Task<(string Result, List<string> Trace)> Run(IRequestExecutor executor, params Type[] middlewares) => Run(executor, false, middlewares);
    static Task<(string Result, List<string> Trace)> RunShared(params Type[] middlewares) => Run(new DirectExecutor(), true, middlewares);

    static async Task<(string Result, List<string> Trace)> Run(IRequestExecutor executor, bool shared, Type[] middlewares)
    {
        var (context, trace) = Context(shared, middlewares);
        return (await executor.Request(context, new ChainRequest(), CancellationToken.None), trace);
    }


    static (MockMediatorContext Context, List<string> Trace) Context(bool shared, params Type[] middlewares)
    {
        var scope = Services(shared, middlewares).BuildServiceProvider().CreateScope();
        return (new MockMediatorContext { ServiceScope = scope, Message = new ChainRequest() }, scope.ServiceProvider.GetRequiredService<List<string>>());
    }


    static ServiceCollection Services(bool shared, params Type[] middlewares)
    {
        var services = new ServiceCollection();
        services.AddLogging(x => x.SetMinimumLevel(LogLevel.Trace));
        services.AddConfiguration();
        services.AddSingleton<List<string>>();
        services.AddSingleton<IRequestHandler<ChainRequest, string>, ChainHandler>();
        foreach (var middleware in middlewares)
            services.AddScoped(typeof(IRequestMiddleware<,>), middleware);

        if (shared)
            services.AddSharedRequestChain(middlewares).ShouldBeEmpty();

        return services;
    }


    sealed class DirectExecutor : RequestExecutor
    {
        public override bool CanHandle<TResult>(IRequest<TResult> request) => request is ChainRequest;

        public override Task<TResult> Request<TResult>(IMediatorContext context, IRequest<TResult> request, CancellationToken cancellationToken)
        {
            context.Message.ShouldNotBeNull();
            if (context is MockMediatorContext mock)
                mock.Message = request;

            // not a cast: the shared chain hands out a task of object
            return Unsafe.As<Task<TResult>>(this.Execute<ChainRequest, string>((ChainRequest)(object)request, context, cancellationToken));
        }
    }
}

public class ChainRequest : IRequest<string>;

public class ChainHandler(List<string> trace) : IRequestHandler<ChainRequest, string>
{
    public ChainRequest? Request { get; private set; }
    public CancellationToken Token { get; private set; }

    public Task<string> Handle(ChainRequest request, IMediatorContext context, CancellationToken cancellationToken)
    {
        trace.Add("Handler");
        (this.Request, this.Token) = (request, cancellationToken);
        return Task.FromResult("done");
    }
}

public class ChainPlain<TRequest, TResult>(List<string> trace) : IRequestMiddleware<TRequest, TResult> where TRequest : IRequest<TResult>
{
    public Task<TResult> Process(IMediatorContext context, RequestHandlerDelegate<TResult> next, CancellationToken cancellationToken)
    {
        trace.Add("Plain");
        return next();
    }
}

[MiddlewareOrder(10)]
public class ChainLate<TRequest, TResult>(List<string> trace) : IRequestMiddleware<TRequest, TResult> where TRequest : IRequest<TResult>
{
    public Task<TResult> Process(IMediatorContext context, RequestHandlerDelegate<TResult> next, CancellationToken cancellationToken)
    {
        trace.Add("Late");
        return next();
    }
}

[MiddlewareOrder(-10)]
public class ChainEarly<TRequest, TResult>(List<string> trace) : IRequestMiddleware<TRequest, TResult> where TRequest : IRequest<TResult>
{
    public Task<TResult> Process(IMediatorContext context, RequestHandlerDelegate<TResult> next, CancellationToken cancellationToken)
    {
        trace.Add("Early");
        return next();
    }
}

public class ChainAsync<TRequest, TResult>(List<string> trace) : IRequestMiddleware<TRequest, TResult> where TRequest : IRequest<TResult>
{
    public async Task<TResult> Process(IMediatorContext context, RequestHandlerDelegate<TResult> next, CancellationToken cancellationToken)
    {
        trace.Add("Async");
        await Task.Yield();
        var result = await next();
        trace.Add("/Async");
        return result;
    }
}

public class ChainRetry<TRequest, TResult>(List<string> trace) : IRequestMiddleware<TRequest, TResult> where TRequest : IRequest<TResult>
{
    public async Task<TResult> Process(IMediatorContext context, RequestHandlerDelegate<TResult> next, CancellationToken cancellationToken)
    {
        trace.Add("Retry");
        await next();
        return await next();
    }
}

public class ChainShort<TRequest, TResult>(List<string> trace) : IRequestMiddleware<TRequest, TResult> where TRequest : IRequest<TResult>
{
    public Task<TResult> Process(IMediatorContext context, RequestHandlerDelegate<TResult> next, CancellationToken cancellationToken)
    {
        trace.Add("Short");
        return Task.FromResult((TResult)(object)"short");
    }
}

public class ChainThrows<TRequest, TResult> : IRequestMiddleware<TRequest, TResult> where TRequest : IRequest<TResult>
{
    public Task<TResult> Process(IMediatorContext context, RequestHandlerDelegate<TResult> next, CancellationToken cancellationToken)
        => throw new InvalidOperationException("thrown");
}

public class ChainCancels<TRequest, TResult> : IRequestMiddleware<TRequest, TResult> where TRequest : IRequest<TResult>
{
    public Task<TResult> Process(IMediatorContext context, RequestHandlerDelegate<TResult> next, CancellationToken cancellationToken)
        => throw new OperationCanceledException();
}

public static class ChainFlow
{
    public static readonly AsyncLocal<string?> Value = new();
}

public class ChainFlows<TRequest, TResult> : IRequestMiddleware<TRequest, TResult> where TRequest : IRequest<TResult>
{
    public Task<TResult> Process(IMediatorContext context, RequestHandlerDelegate<TResult> next, CancellationToken cancellationToken)
    {
        ChainFlow.Value.Value = "inside";
        return next();
    }
}
