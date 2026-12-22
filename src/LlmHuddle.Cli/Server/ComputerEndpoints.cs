using LlmHuddle.Infrastructure.Collaboration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace LlmHuddle.Cli.Server;

/// <summary>The owner's list of other computers. A computer is only saved after Huddle connected to it once.</summary>
internal static class ComputerEndpoints
{
    internal sealed record NewComputer(string Name, string Kind, string Target, string? Namespace = null, string? Container = null, string? Context = null);

    internal static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/operator/computers");
        group.AddEndpointFilter(async (ctx, next) =>
        {
            try { return await next(ctx); }
            catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
            catch (InvalidOperationException e) { return Results.Conflict(new { error = e.Message }); }
        });
        group.MapGet("", (NativeDestinationStore store) => Results.Ok(new { items = List(store) }));
        group.MapPost("", async (NewComputer body, NativeDestinationStore store, RemoteComputers computers, CancellationToken ct) =>
        {
            var computer = new Computer(body.Name?.Trim()!, body.Kind, body.Target?.Trim()!) { Namespace = body.Namespace, Container = body.Container, Context = body.Context }.Validated();
            var check = await computers.CheckAsync(computer, null, ct);
            if (check.Connected) store.SaveComputer(computer with { Tools = check.Tools });
            return check.Connected ? Results.Ok(new { computer.Name, check.Detail, check.Found, check.Tools }) : Results.Conflict(new { error = check.Detail });
        });
        group.MapPost("/{name}/check", async (string name, NativeDestinationStore store, RemoteComputers computers, CancellationToken ct) =>
        {
            if (store.Computers().FirstOrDefault(c => c.Name == name) is not { } computer) return Results.NotFound(new { error = "This computer is not in Huddle." });
            var check = await computers.CheckAsync(computer, null, ct);
            // A computer that is switched off keeps what was found out before.
            if (check.Connected && check.Tools != computer.Tools) store.SaveComputer(computer with { Tools = check.Tools });
            return Results.Ok(check);
        });
        group.MapDelete("/{name}", (string name, NativeDestinationStore store) =>
            store.RemoveComputer(name) ? Results.Ok(new { items = List(store) }) : Results.NotFound(new { error = "This computer is not in Huddle." }));
    }

    private static object[] List(NativeDestinationStore store)
    {
        var agents = store.RemoteAgents();
        return store.Computers().Select(c => (object)new { c.Name, c.Kind, c.Target, c.Namespace, c.Container, c.Context, c.Tools,
            agents = agents.Where(a => a.Value == c.Name).Select(a => a.Key).Order(StringComparer.Ordinal).ToArray() }).ToArray();
    }
}
