using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Moav.Gateway.Tests.History.Integration;

/// <summary>
/// Not a test on its own: scripts/m4-parity.mjs starts it to own the gateways both SDK drivers use. It serves a loopback
/// control API and exits on <c>/shutdown</c>, or fails after a hard deadline.
/// </summary>
public sealed class M4ParityHostTests
{
    private const string ControlFile = "MOAV_M4_CONTROL_FILE";

    private sealed record Command(string? Clock, bool History, int? QueueCapacity, string? Entity, int[]? Levels,
        int Milliseconds, string? Revision, bool FreshDatabase);

    private sealed record Instance(M4Gateway Gateway, string? Database);

    [Fact]
    public async Task ServeParityGateways()
    {
        var file = Environment.GetEnvironmentVariable(ControlFile);
        Assert.SkipWhen(string.IsNullOrEmpty(file), "Run through scripts/m4-parity.mjs.");
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("moav-m4-");
        var instances = new ConcurrentDictionary<string, Instance>();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var next = 0;
        var dataset = JsonElement.Parse(await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "fixtures", "m4-parity", "dataset.json"), token));

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var control = builder.Build();
        control.MapPost("/open", async (Command command) =>
        {
            var id = Interlocked.Increment(ref next).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var database = command.History ? Path.Combine(directory.FullName, $"{id}.sqlite") : null;
            TimeProvider clock = command.Clock switch
            {
                "manual" => new FakeTimeProvider(DateTimeOffset.UtcNow),
                "dataset" => new FakeTimeProvider(dataset.GetProperty("now").GetDateTimeOffset()),
                _ => TimeProvider.System,
            };
            var gateway = await M4Gateway.StartAsync(clock, database, queueCapacity: command.QueueCapacity, token: token);
            instances[id] = new(gateway, database);
            if (command.Clock == "dataset")
            {
                await gateway.SeedAsync(dataset, token);
            }

            return Results.Ok(new { id, url = gateway.Address });
        });
        control.MapPost("/{id}/emit", async (string id, Command command) =>
        {
            await instances[id].Gateway.EmitAsync(command.Entity ?? "unit-a", command.Levels!);
            return Results.Ok(new { });
        });
        control.MapPost("/{id}/advance", (string id, Command command) =>
        {
            instances[id].Gateway.Advance(TimeSpan.FromMilliseconds(command.Milliseconds));
            return Results.Ok(new { });
        });
        control.MapPost("/{id}/disconnect", async (string id) =>
        {
            await instances[id].Gateway.DisconnectAsync();
            return Results.Ok(new { });
        });
        control.MapPost("/{id}/reconnect", (string id) =>
        {
            instances[id].Gateway.Gate.Open();
            return Results.Ok(new { });
        });
        control.MapPost("/{id}/retain", async (string id) =>
        {
            await instances[id].Gateway.RetainAsync(token);
            return Results.Ok(new { });
        });
        control.MapPost("/{id}/restart", async (string id, Command command) =>
        {
            var (gateway, database) = instances[id];
            await gateway.DisposeAsync();
            database = command.FreshDatabase ? Path.Combine(directory.FullName, $"{id}-{Guid.NewGuid():N}.sqlite") : database;
            var replacement = await M4Gateway.StartAsync(TimeProvider.System, database,
                command.Revision ?? "demo-a-r1", token: token);
            instances[id] = new(replacement, database);
            return Results.Ok(new { id, url = replacement.Address });
        });
        control.MapPost("/{id}/stats", (string id) => Results.Ok(instances[id].Gateway.Stats()));
        control.MapPost("/{id}/close", async (string id) =>
        {
            if (instances.TryRemove(id, out var instance))
            {
                await instance.Gateway.DisposeAsync();
            }

            return Results.Ok(new { });
        });
        control.MapPost("/shutdown", () =>
        {
            stopped.TrySetResult();
            return Results.Ok(new { });
        });

        try
        {
            await control.StartAsync(token);
            var address = control.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            await File.WriteAllTextAsync(file + ".tmp", address, token);
            File.Move(file + ".tmp", file!, overwrite: true);
            await stopped.Task.WaitAsync(TimeSpan.FromMinutes(5), token);
        }
        finally
        {
            foreach (var instance in instances.Values)
            {
                instance.Gateway.Gate.Open();
                await instance.Gateway.DisposeAsync();
            }

            await control.StopAsync(CancellationToken.None);
            directory.Delete(true);
        }
    }
}
