using Shiny.Mediator.Infrastructure;
using Shiny.Mediator.Infrastructure.Impl;

namespace Shiny.Mediator.Tests;


/// <summary>
/// The executor generated for the handlers of this assembly: an index over the request types and a dispatch that does not depend on the
/// result type. Which requests it takes is unchanged - derived requests and requests handled through an interface included.
/// </summary>
public class GeneratedRequestExecutorTests
{
    [Fact]
    public async Task A_request_runs_its_handler()
        => (await Send(new ExecutorTextRequest("x"))).ShouldBe("text x");


    [Fact]
    public async Task A_value_type_result_comes_back_unchanged()
        => (await Send(new ExecutorNumberRequest())).ShouldBe(42);


    [Fact]
    public async Task A_covariant_result_is_unwrapped()
    {
        IRequest<object> request = new ExecutorTextRequest("x");
        (await Send(request)).ShouldBe("text x");
    }


    [Fact]
    public async Task A_derived_request_goes_to_the_handler_of_its_base()
        => (await Send(new ExecutorDerivedRequest())).ShouldBe("text derived");


    [Fact]
    public async Task A_request_handled_through_an_interface_is_taken()
        => (await Send(new ExecutorShapeRequest())).ShouldBe("shape");


    [Fact]
    public void An_unknown_request_is_left_to_the_fallback()
        => Build().GetRequiredService<IMediatorDirector>().GetRequestExecutor(new ExecutorUnknownRequest()).ShouldBeOfType<LocalRequestExecutor>();


    [Fact]
    public async Task A_failing_handler_reports_through_the_task()
    {
        var task = Send(new ExecutorTextRequest("fail"));
        (await Should.ThrowAsync<InvalidOperationException>(task)).Message.ShouldBe("failed");
    }


    static async Task<TResult> Send<TResult>(IRequest<TResult> request)
    {
        var services = Build();
        services.GetRequiredService<IMediatorDirector>().GetRequestExecutor(request).ShouldNotBeOfType<LocalRequestExecutor>();
        return (await services.GetRequiredService<IMediator>().Request(request)).Result;
    }

    static IServiceProvider Build()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddConfiguration();
        services.AddShinyMediator(x => x.AddMediatorRegistry(), includeStandardMiddleware: false);
        return services.BuildServiceProvider();
    }
}


public record ExecutorTextRequest(string Text) : IRequest<string>;

public record ExecutorDerivedRequest() : ExecutorTextRequest("derived");

public record ExecutorNumberRequest : IRequest<int>;

public interface IExecutorShapeRequest : IRequest<string>;

public record ExecutorShapeRequest : IExecutorShapeRequest;

public record ExecutorUnknownRequest : IRequest<string>;


[MediatorSingleton]
public class ExecutorTextHandler : IRequestHandler<ExecutorTextRequest, string>
{
    public Task<string> Handle(ExecutorTextRequest request, IMediatorContext context, CancellationToken cancellationToken)
        => request.Text == "fail" ? throw new InvalidOperationException("failed") : Task.FromResult("text " + request.Text);
}

[MediatorSingleton]
public class ExecutorNumberHandler : IRequestHandler<ExecutorNumberRequest, int>
{
    public Task<int> Handle(ExecutorNumberRequest request, IMediatorContext context, CancellationToken cancellationToken) => Task.FromResult(42);
}

[MediatorSingleton]
public class ExecutorShapeHandler : IRequestHandler<IExecutorShapeRequest, string>
{
    public Task<string> Handle(IExecutorShapeRequest request, IMediatorContext context, CancellationToken cancellationToken) => Task.FromResult("shape");
}
