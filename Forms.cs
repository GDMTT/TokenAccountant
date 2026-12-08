using System.Text.Json;
using System.Xml;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.WebUtilities;
using static TokenAccountant.Values;

namespace TokenAccountant;

internal static class Forms
{
    private const long Limit = 64L * 1024 * 1024;

    internal static void Map(WebApplication app)
    {
        app.MapPost("/forms/{operation}", async (string operation, HttpContext context, IAntiforgery antiforgery, Storage storage, Scanner scanner, GitHub git) =>
        {
            if (!context.Request.HasFormContentType) return Results.BadRequest();
            IFormCollection form;
            try
            {
                await antiforgery.ValidateRequestAsync(context);
                form = await context.Request.ReadFormAsync(context.RequestAborted);
            }
            catch (Exception error) when (error is AntiforgeryValidationException or InvalidDataException or BadHttpRequestException)
            {
                return Results.BadRequest("Reload the dashboard and submit the form again.");
            }
            var requested = form["return"].ToString();
            var target = requested.Length > 0 && requested[0] == '/' && !requested.StartsWith("//") &&
                !requested.Contains('\\') && !requested.Any(char.IsControl) ? requested : "/";
            string? message;
            try
            {
                switch (operation)
                {
                    case "refresh":
                        scanner.Refresh();
                        var timeout = DateTimeOffset.UtcNow.AddSeconds(5);
                        while (scanner.Status.Scanning && DateTimeOffset.UtcNow < timeout)
                            await Task.Delay(200, context.RequestAborted);
                        return Results.LocalRedirect(target);
                    case "import":
                        if (form.Files.Count is 0 or > 20) throw new InvalidDataException("Select up to 20 JSON files.");
                        List<Session> sessions = [];
                        List<TestRun> runs = [];
                        foreach (var file in form.Files)
                        {
                            if (file.Length > Limit) throw new InvalidDataException("Files must be smaller than 64 MB.");
                            await using var stream = file.OpenReadStream();
                            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: context.RequestAborted);
                            var data = Imports.Read(document.RootElement);
                            sessions.AddRange(data.Sessions);
                            runs.AddRange(data.Runs);
                        }
                        storage.SaveImport(new(sessions.ToArray(), runs.ToArray()));
                        message = $"Imported {sessions.Count} sessions and {runs.Count} test runs.";
                        break;
                    case "junit":
                        if (form.Files.GetFile("file") is not { } junit || junit.Length == 0) throw new InvalidDataException("Choose a JUnit XML report.");
                        if (junit.Length > Limit) throw new InvalidDataException("Files must be smaller than 64 MB.");
                        await using (var stream = junit.OpenReadStream())
                        {
                            var run = await Imports.Junit(stream, Path.GetFileName(junit.FileName), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                                form["project"].ToString(), Positive(form, "pr"), Positive(form, "issue"),
                                long.TryParse(form["created"], out var count) && count >= 0 ? count : null, form["at"].ToString());
                            storage.SaveImport(new([], [run]));
                        }
                        message = "Test results imported.";
                        break;
                    case "sync":
                        var repo = await git.Sync(form["project"].ToString(), context.RequestAborted);
                        message = $"Synced {repo.Pulls.Length} pull requests and {repo.Issues.Length} issues.";
                        break;
                    case "link":
                        var project = Repository(form["project"].ToString());
                        var id = form["session"].ToString();
                        var pr = Positive(form, "pr");
                        if (project.Length == 0 || id.Length is 0 or > 500 || !pr.HasValue)
                            throw new InvalidDataException("Enter a repository and a valid pull request number.");
                        storage.SaveLink(new(id, project, pr.Value), form["remove"] == "true");
                        message = "Pull request links updated.";
                        break;
                    case "alias":
                        var alias = Repository(form["project"].ToString());
                        var path = form["path"].ToString();
                        if (alias.Length == 0 || path.Length is 0 or > 1000) throw new InvalidDataException("Enter a workspace and GitHub repository.");
                        storage.SaveAlias(new(path, alias));
                        message = "Workspace mapping saved.";
                        break;
                    default: return Results.NotFound();
                }
                return Results.LocalRedirect(QueryHelpers.AddQueryString(target, "notice", message));
            }
            catch (Exception error) when (error is InvalidDataException or InvalidOperationException or JsonException or XmlException or SqliteException)
            {
                return Results.LocalRedirect(QueryHelpers.AddQueryString(target, "error", error.Message));
            }
        });
    }

    private static int? Positive(IFormCollection form, string key) => int.TryParse(form[key], out var value) && value > 0 ? value : null;
}
