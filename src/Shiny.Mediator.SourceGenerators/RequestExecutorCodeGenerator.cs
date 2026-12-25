using System;
using System.Collections.Generic;
using System.Text;

namespace Shiny.Mediator.SourceGenerators;


/// <summary>
/// The part of a generated request executor behind its IndexOf(request): Request&lt;TResult&gt; and the way to the handler's Execute.
/// </summary>
static class RequestExecutorCodeGenerator
{
    // Mono (WebAssembly) resolves everything a method calls when the method first runs - interpreted or compiled ahead of time. One switch
    // over all requests of a module instantiated Execute for each of them on the first request; now only its group is touched.
    const int GroupSize = 16;


    // The arms must not depend on TResult: under NativeAOT the runtime builds the generic dictionary of Request<TResult> for every
    // new result type, and an arm like As<Result_i, TResult> put every request of the module into each of these dictionaries.
    public static void AppendRequest(StringBuilder sb, IReadOnlyList<(string Request, string Result)> requests)
    {
        sb.AppendLine("    public override global::System.Threading.Tasks.Task<TResult> Request<TResult>(");
        sb.AppendLine("        global::Shiny.Mediator.IMediatorContext context,");
        sb.AppendLine("        global::Shiny.Mediator.IRequest<TResult> request,");
        sb.AppendLine("        global::System.Threading.CancellationToken cancellationToken)");
        sb.AppendLine("    {");
        sb.AppendLine("        var index = IndexOf(request);");
        sb.AppendLine("        var task = this.Dispatch(index, request, context, cancellationToken);");
        sb.AppendLine("        // TResult is the declared result unless the caller asked through a covariant base (IRequest<out TResult>)");
        sb.AppendLine("        if (task is global::System.Threading.Tasks.Task<TResult> declared)");
        sb.AppendLine("            return declared;");
        sb.AppendLine();
        sb.AppendLine("        // A chain shared by all contracts (SharedRequestChain) hands out a task of object, which is only awaited");
        sb.AppendLine("        return task is global::System.Threading.Tasks.Task<object>");
        sb.AppendLine("            ? global::System.Runtime.CompilerServices.Unsafe.As<global::System.Threading.Tasks.Task<TResult>>(task)");
        sb.AppendLine("            : Await<TResult>(index, task);");
        sb.AppendLine("    }");
        sb.AppendLine();
        AppendSwitch(
            sb,
            requests.Count,
            "global::System.Threading.Tasks.Task Dispatch",
            "object request, global::Shiny.Mediator.IMediatorContext context, global::System.Threading.CancellationToken cancellationToken",
            "request, context, cancellationToken",
            i => $"this.Execute<{requests[i].Request}, {requests[i].Result}>(({requests[i].Request})request, context, cancellationToken)",
            "\"Unknown request type \" + request.GetType().FullName"
        );
        sb.AppendLine();
        sb.AppendLine("    static async global::System.Threading.Tasks.Task<TResult> Await<TResult>(int index, global::System.Threading.Tasks.Task task)");
        sb.AppendLine("        => (TResult)await Box(index, task).ConfigureAwait(false);");
        sb.AppendLine();
        sb.AppendLine("    static async global::System.Threading.Tasks.Task<object> Boxed<T>(global::System.Threading.Tasks.Task task)");
        sb.AppendLine("        => await ((global::System.Threading.Tasks.Task<T>)task).ConfigureAwait(false);");
        sb.AppendLine();
        AppendSwitch(
            sb,
            requests.Count,
            "static global::System.Threading.Tasks.Task<object> Box",
            "global::System.Threading.Tasks.Task task",
            "task",
            i => $"Boxed<{requests[i].Result}>(task)",
            "\"Unknown request index\""
        );
    }


    // One method up to GroupSize requests, otherwise one per group behind a switch over the groups
    static void AppendSwitch(StringBuilder sb, int count, string signature, string parameters, string arguments, Func<int, string> arm, string error)
    {
        if (count <= GroupSize)
        {
            AppendMethod(signature, 0, count, arm);
            return;
        }

        var name = signature.Substring(signature.LastIndexOf(' ') + 1);
        AppendMethod(signature, 0, (count + GroupSize - 1) / GroupSize, group => $"{name}{group}(index, {arguments})", $"(index / {GroupSize})");
        for (var first = 0; first < count; first += GroupSize)
        {
            sb.AppendLine();
            AppendMethod($"{signature}{first / GroupSize}", first, Math.Min(first + GroupSize, count), arm);
        }

        void AppendMethod(string head, int from, int to, Func<int, string> value, string selector = "index")
        {
            sb.AppendLine($"    {head}(int index, {parameters})");
            sb.AppendLine($"        => {selector} switch");
            sb.AppendLine("        {");
            for (var i = from; i < to; i++)
                sb.AppendLine($"            {i} => {value(i)},");
            sb.AppendLine($"            _ => throw new global::System.InvalidOperationException({error})");
            sb.AppendLine("        };");
        }
    }
}
