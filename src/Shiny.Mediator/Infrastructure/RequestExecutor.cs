using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Shiny.Mediator.Infrastructure;


/// <summary>
/// Base class for custom <see cref="IRequestExecutor"/> implementations. Exposes a protected
/// <see cref="Execute{TRequest,TResult}"/> helper that resolves the registered handler and runs it through
/// the ordered middleware chain - reuse it when implementing alternative dispatch strategies.
/// </summary>
public abstract class RequestExecutor : IRequestExecutor
{
    /// <inheritdoc/>
    public abstract Task<TResult> Request<TResult>(
        IMediatorContext context,
        IRequest<TResult> request,
        CancellationToken cancellationToken
    );

    /// <inheritdoc/>
    public abstract bool CanHandle<TResult>(IRequest<TResult> request);


    /// <summary>
    /// Runs the strongly-typed request through its handler and middleware. Use this from
    /// <see cref="Request{TResult}"/> overrides when you need the standard local dispatch behaviour.
    /// </summary>
    /// <remarks>
    /// Every contract closes this method and all it touches, and on WebAssembly each closed method is built at runtime
    /// (about 300 of them per contract with LINQ, an async state machine and a logger of its own type).
    /// So whatever does not depend on the contract is kept out of here.
    /// With a <see cref="SharedRequestChain"/> the returned task may be one of <c>object</c>: await it or hand it on, but do not cast it.
    /// </remarks>
    protected Task<TResult> Execute<TRequest, TResult>(
        TRequest request,
        IMediatorContext context,
        CancellationToken cancellationToken
    ) where TRequest : IRequest<TResult>
    {
        try
        {
            var services = context.ServiceScope.ServiceProvider;
            if (services.GetService(typeof(IRequestHandler<TRequest, TResult>)) is not IRequestHandler<TRequest, TResult> requestHandler)
                throw new InvalidOperationException("No request handler found for " + request.GetType().FullName);

            context.MessageHandler = requestHandler;
            return !typeof(TResult).IsValueType && SharedRequestChain.For(context, typeof(TRequest)) is { } shared
                ? shared.Run<TResult>(new SharedRequestHandler<TRequest, TResult>(requestHandler), context, DebugLogger(services), cancellationToken)
                : ExecuteOwn(requestHandler, context, services, cancellationToken);
        }
        catch (Exception exception)
        {
            return Failed<TResult>(exception);
        }
    }


    static Task<TResult> ExecuteOwn<TRequest, TResult>(
        IRequestHandler<TRequest, TResult> requestHandler,
        IMediatorContext context,
        IServiceProvider services,
        CancellationToken cancellationToken
    ) where TRequest : IRequest<TResult>
    {
        var middlewares = context.BypassMiddlewareEnabled
            ? []
            : MiddlewareOrderResolver.InOrder(services.GetService(typeof(IEnumerable<IRequestMiddleware<TRequest, TResult>>)));

        return new RequestStep<TRequest, TResult>(requestHandler, middlewares, 0, context, DebugLogger(services), cancellationToken).Invoke();
    }


    static ILogger? DebugLogger(IServiceProvider services)
        => services.GetService<ILogger<RequestExecutor>>() is { } logger && logger.IsEnabled(LogLevel.Debug) ? logger : null;


    // The async builder decides between a faulted and a cancelled task, exactly as if the chain itself had thrown.
    static async Task<TResult> Failed<TResult>(Exception exception)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        ExceptionDispatchInfo.Throw(exception);
        return default!;
    }
}


/// <summary>
/// One step of the chain around a request handler: the middleware at <paramref name="index"/>, or the handler itself after the last one.
/// A middleware may call its <c>next</c> more than once (retries), so a step keeps no state.
/// </summary>
sealed class RequestStep<TRequest, TResult>(
    IRequestHandler<TRequest, TResult> handler,
    object[] middlewares,
    int index,
    IMediatorContext context,
    ILogger? logger,
    CancellationToken cancellationToken
) where TRequest : IRequest<TResult>
{
    public Task<TResult> Invoke()
    {
        using var activity = context.StartActivity(index < middlewares.Length ? "Middleware" : "Handler");
        if (index == middlewares.Length)
        {
            logger?.LogDebug("Executing request handler {RequestHandlerType}", context.MessageHandler?.GetType().FullName);
            return handler.Handle((TRequest)context.Message, context, cancellationToken);
        }

        var middleware = (IRequestMiddleware<TRequest, TResult>)middlewares[index];
        logger?.LogDebug("Executing request middleware {MiddlewareType}", middleware.GetType().FullName);
        var next = new RequestStep<TRequest, TResult>(handler, middlewares, index + 1, context, logger, cancellationToken);
        return middleware.Process(context, next.Invoke, cancellationToken);
    }
}
