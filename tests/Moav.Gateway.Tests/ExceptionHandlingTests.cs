using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Moav.Gateway.Tests;

public sealed class ExceptionHandlingTests(GatewayFactory factory) : IClassFixture<GatewayFactory>
{
    private const string ThrowPath = "/test-only/throw";
    private const string SecretMessage = "synthetic failure detail that must not leak";

    [Fact]
    public async Task Unhandled_exception_returns_problem_details_without_exception_details()
    {
        using var throwingFactory = factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<IStartupFilter, ThrowingEndpointFilter>()));
        using var client = throwingFactory.CreateClient();

        using var response = await client.GetAsync(new Uri(ThrowPath, UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var problem = JsonDocument.Parse(text);
        Assert.Equal(500, problem.RootElement.GetProperty("status").GetInt32());
        Assert.DoesNotContain(SecretMessage, text, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(InvalidOperationException), text, StringComparison.Ordinal);
        Assert.DoesNotContain("stack", text, StringComparison.OrdinalIgnoreCase);
    }

    // Appends a terminal middleware after the gateway pipeline, inside its exception handler.
    private sealed class ThrowingEndpointFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            next(app);
            app.Run(context => context.Request.Path == ThrowPath
                ? throw new InvalidOperationException(SecretMessage)
                : Task.CompletedTask);
        };
    }
}
