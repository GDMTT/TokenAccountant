using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using TokenAccountant;
using TokenAccountant.Components;
using static TokenAccountant.Values;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole();
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
var rawPort = Environment.GetEnvironmentVariable("TOKEN_ACCOUNTANT_PORT") ?? "4719";
if (!int.TryParse(rawPort, CultureInfo.InvariantCulture, out var port) || port is < 0 or > 65535)
    throw new InvalidOperationException("TOKEN_ACCOUNTANT_PORT must be between 0 and 65535.");
builder.WebHost.ConfigureKestrel(options =>
{
    options.Listen(IPAddress.Loopback, port);
    options.Limits.MaxRequestBodySize = 64 * 1024 * 1024;
});
builder.Services.AddRazorComponents();
builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
builder.Services.AddSingleton<Storage>();
builder.Services.AddSingleton<Scanner>();
builder.Services.AddHostedService(services => services.GetRequiredService<Scanner>());
builder.Services.AddSingleton<GitHub>();
var app = builder.Build();

app.Use(async (context, next) =>
{
    if (context.Request.Host.Host is not ("localhost" or "127.0.0.1"))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    var origin = context.Request.Headers.Origin.ToString();
    if (origin.Length > 0 && !string.Equals(origin, $"{context.Request.Scheme}://{context.Request.Host}", StringComparison.OrdinalIgnoreCase))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    if (!context.Request.Path.Equals("/styles.css")) context.Response.Headers.CacheControl = "no-store";
    await next();
});
app.UseStaticFiles();
app.UseAntiforgery();

var api = app.MapGroup("/api");
api.MapGet("/data", (Storage store) => Results.Json(store.Read(), Json));
api.MapGet("/status", (Scanner scanner) => Results.Json(scanner.Status, Json));
api.MapPost("/refresh", (Scanner scanner) => { scanner.Refresh(); return Results.Json(new { }); });
api.MapPost("/import", (JsonElement input, Storage store) => Api(() =>
{
    var data = Imports.Read(input);
    store.SaveImport(data);
    return new { sessions = data.Sessions.Length, testRuns = data.Runs.Length };
}));
api.MapPost("/link", (JsonElement input, Storage store) => Api(() =>
{
    var project = Repository(input.Text("project"));
    var pr = input.Number("pr");
    var session = input.Text("session");
    if (project.Length == 0 || pr is not (> 0 and <= int.MaxValue) || string.IsNullOrEmpty(session) || session.Length > 500)
        throw new InvalidDataException("Enter a repository and a valid pull request number.");
    store.SaveLink(new(session, project, (int)pr.Value), input.True("remove"));
    return new { };
}));
api.MapPost("/alias", (JsonElement input, Storage store) => Api(() =>
{
    var project = Repository(input.Text("project"));
    var path = input.Text("path");
    if (project.Length == 0 || string.IsNullOrWhiteSpace(path) || path.Length > 1000)
        throw new InvalidDataException("Enter a workspace and GitHub repository.");
    store.SaveAlias(new(path, project));
    return new { };
}));
api.MapPost("/sync", async (JsonElement input, GitHub gitHub, CancellationToken stop) =>
{
    try
    {
        var result = await gitHub.Sync(input.Text("project") ?? "", stop);
        return Results.Json(new { pulls = result.Pulls.Length, issues = result.Issues.Length });
    }
    catch (Exception error) when (error is InvalidDataException or InvalidOperationException)
    {
        return Results.BadRequest(new { error = error.Message });
    }
});
Forms.Map(app);
app.MapRazorComponents<App>();
app.Run();

static IResult Api<T>(Func<T> call)
{
    try { return Results.Json(call()); }
    catch (Exception error) when (error is InvalidDataException or JsonException or SqliteException)
    {
        return Results.BadRequest(new { error = error.Message });
    }
}
