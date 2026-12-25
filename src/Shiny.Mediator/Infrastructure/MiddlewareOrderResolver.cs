using System.Collections.Concurrent;
using System.Reflection;

namespace Shiny.Mediator.Infrastructure;

static class MiddlewareOrderResolver
{
    static readonly ConcurrentDictionary<Type, int> OrderCache = new();

    public static IEnumerable<T> OrderMiddleware<T>(IEnumerable<T> middlewares)
        => middlewares.OrderBy(m => GetOrder(m!));


    /// <summary>
    /// The same order as <see cref="OrderMiddleware{T}"/> for the <c>IEnumerable&lt;T&gt;</c> a container handed out, but untyped:
    /// LINQ over a middleware type is closed again for every contract.
    /// </summary>
    public static object[] InOrder(object? middlewares)
    {
        if (middlewares is not IEnumerable<object> resolved)
            return [];

        var ordered = resolved as object[] ?? new List<object>(resolved).ToArray();
        for (var i = 1; i < ordered.Length; i++)
        {
            var middleware = ordered[i];
            var order = GetOrder(middleware);
            var at = i;
            while (at > 0 && GetOrder(ordered[at - 1]) > order)
                at--;

            if (at == i)
                continue;

            // never sort in the array of the container
            if (ReferenceEquals(ordered, resolved))
                ordered = [.. ordered];

            Array.Copy(ordered, at, ordered, at + 1, i - at);
            ordered[at] = middleware;
        }
        return ordered;
    }


    // The attribute sits on the open type, so it is read once and not again for every contract that closes the middleware.
    static int GetOrder(object middleware)
        => OrderCache.GetOrAdd(
            middleware.GetType(),
            static type => type.IsConstructedGenericType
                ? OrderCache.GetOrAdd(type.GetGenericTypeDefinition(), ReadOrder)
                : ReadOrder(type)
        );


    static int ReadOrder(Type type) => type.GetCustomAttribute<MiddlewareOrderAttribute>()?.Order ?? 0;
}
