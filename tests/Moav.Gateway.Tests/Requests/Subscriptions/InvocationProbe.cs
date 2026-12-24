using Microsoft.Extensions.DependencyInjection;
using Moav.Contracts.Requests;
using Moav.Gateway.Composition;
using Moav.Provider.Abstractions;

namespace Moav.Gateway.Tests.Requests.Subscriptions;

/// <summary>Observe actual executor entries independently of the durable request transitions.</summary>
public static class InvocationProbe
{
    public static void Install(IServiceCollection services, Action<string> record) =>
        services.AddSingleton<IProviderFactory>(new Factory(record));

    private sealed class Factory(Action<string> record) : IProviderFactory
    {
        public ComposedProvider Create(ProviderOptions options, TimeProvider time)
        {
            var provider = ProviderComposition.Create(options, time)!;
            return provider with { Operations = new Executor(provider.Operations!, record) };
        }
    }

    private sealed class Executor(IOperationExecutor inner, Action<string> record) : IOperationExecutor
    {
        public Task<OperationResult> ExecuteAsync(
            OperationInvocation invocation, IProgress<RequestProgress> progress, CancellationToken cancellationToken)
        {
            record(invocation.RequestId);
            return inner.ExecuteAsync(invocation, progress, cancellationToken);
        }
    }
}
