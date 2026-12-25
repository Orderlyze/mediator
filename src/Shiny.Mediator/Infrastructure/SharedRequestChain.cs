using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Shiny.Mediator.Infrastructure;


/// <summary>
/// One set of middlewares for the requests of all contracts, closed over <c>IRequest&lt;object&gt;</c> and <c>object</c>.
/// Normally every contract closes every open middleware with its state machine. On WebAssembly the runtime builds each of these methods
/// while the app runs - with ten middlewares about 200 per contract, most of the time a first request takes.
/// </summary>
/// <remarks>
/// Off unless registered through <see cref="SharedRequestChainExtensions.AddSharedRequestChain"/>. A contract keeps a chain of its own if its
/// result is a value type, if it was registered with one, or if a middleware needs its result type (<see cref="INeedsResultType"/>).
/// So does a request handled through a base type or an interface: in the shared chain the contract is always the type of the message.
/// The middlewares are resolved once from the root container and live as long as it does.
/// </remarks>
public sealed class SharedRequestChain
{
    readonly Lazy<object[]> middlewares;
    readonly IReadOnlySet<Type> own;


    internal SharedRequestChain(IServiceProvider root, IReadOnlySet<Type> own)
    {
        this.own = own;
        this.middlewares = new(() => MiddlewareOrderResolver.InOrder(root.GetService(typeof(IEnumerable<IRequestMiddleware<IRequest<object>, object>>))));
    }


    /// <summary>The shared chain if the request of this context may run through it. Its handler has to be set already.</summary>
    internal static SharedRequestChain? For(IMediatorContext context, Type contract)
    {
        if (context.ServiceScope.ServiceProvider.GetService(typeof(SharedRequestChain)) is not SharedRequestChain chain
            || chain.own.Contains(contract)
            || context.Message.GetType() != contract)
            return null;

        foreach (var middleware in chain.middlewares.Value)
        {
            if (middleware is INeedsResultType typed && typed.NeedsResultType(context))
                return null;
        }
        return chain;
    }


    /// <summary>
    /// The task may be one of <c>object</c>. As the task of the result it must only be awaited: a cast or an array of tasks would notice.
    /// </summary>
    internal Task<TResult> Run<TResult>(IRequestHandler<IRequest<object>, object> handler, IMediatorContext context, ILogger? logger, CancellationToken cancellationToken)
        => Unsafe.As<Task<TResult>>(new RequestStep<IRequest<object>, object>(
            handler,
            context.BypassMiddlewareEnabled ? [] : this.middlewares.Value,
            0,
            context,
            logger,
            cancellationToken
        ).Invoke());
}


/// <summary>A middleware that works on the result itself for some requests, for example to store it.</summary>
interface INeedsResultType
{
    bool NeedsResultType(IMediatorContext context);
}


/// <summary>The end of the shared chain: the handler of one contract.</summary>
sealed class SharedRequestHandler<TRequest, TResult>(IRequestHandler<TRequest, TResult> handler)
    : IRequestHandler<IRequest<object>, object> where TRequest : IRequest<TResult>
{
    public Task<object> Handle(IRequest<object> request, IMediatorContext context, CancellationToken cancellationToken)
        => Unsafe.As<Task<object>>(handler.Handle((TRequest)request, context, cancellationToken));
}


public static class SharedRequestChainExtensions
{
    /// <summary>
    /// Sends requests through one <see cref="SharedRequestChain"/>. Call it after everything else is registered.
    /// </summary>
    /// <param name="services">The registrations of the app.</param>
    /// <param name="middlewares">
    /// The open middlewares that work without their type arguments: whatever they need of the contract they read from
    /// <see cref="IMediatorContext.Message"/>, and they only await the task of <c>next</c>.
    /// </param>
    /// <param name="own">Contracts that keep a chain of their own; those with a middleware registered for just them do anyway.</param>
    /// <returns>Open middlewares that are registered but not listed. If there are any, every contract keeps its own chain.</returns>
    public static IReadOnlyList<Type> AddSharedRequestChain(this IServiceCollection services, IReadOnlyCollection<Type> middlewares, params IEnumerable<Type> own)
    {
        var separate = new HashSet<Type>(own);
        var unknown = new List<Type>();
        foreach (var service in services)
        {
            if (!service.ServiceType.IsGenericType || service.ServiceType.GetGenericTypeDefinition() != typeof(IRequestMiddleware<,>))
                continue;

            if (!service.ServiceType.IsGenericTypeDefinition)
                separate.Add(service.ServiceType.GetGenericArguments()[0]);
            else if (service.ImplementationType is { } type && !middlewares.Contains(type))
                unknown.Add(type);
        }

        if (unknown.Count == 0)
            services.AddSingleton(root => new SharedRequestChain(root, separate));

        return unknown;
    }
}
