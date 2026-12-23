using Microsoft.AspNetCore.SignalR;

namespace Moav.Gateway.Diagnostics;

/// <summary>
/// SignalR logs every failed invocation at Error, including deliberate rejections returned to callers.
/// Route only those exceptions through the gateway category so normal ASP.NET filters and server errors stay intact.
/// </summary>
internal sealed class GatewayLoggerFactory(LoggerFactory inner) : ILoggerFactory
{
    public ILogger CreateLogger(string categoryName)
    {
        var logger = inner.CreateLogger(categoryName);
        return categoryName.StartsWith("Microsoft.AspNetCore.SignalR.Internal.DefaultHubDispatcher", StringComparison.Ordinal)
            ? new DispatcherLogger(logger, inner.CreateLogger("Moav.Gateway.Hubs.Requests"))
            : logger;
    }

    public void AddProvider(ILoggerProvider provider) => inner.AddProvider(provider);

    public void Dispose()
    {
        // The container owns the underlying factory.
    }

    private sealed class DispatcherLogger(ILogger dispatcher, ILogger requests) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => dispatcher.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => dispatcher.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error && exception is HubException)
            {
                requests.Log(LogLevel.Information, eventId, state, exception, formatter);
                return;
            }

            dispatcher.Log(logLevel, eventId, state, exception, formatter);
        }
    }
}
