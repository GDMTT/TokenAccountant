using System.ComponentModel;
using System.Text.Json;
using static TokenAccountant.Values;

namespace TokenAccountant;

internal sealed class GitHub(Storage storage)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> syncing = [];
    private const string PullQuery = """
        query($owner: String!, $name: String!, $cursor: String) {
          repository(owner: $owner, name: $name) {
            pullRequests(first: 50, after: $cursor, states: [CLOSED, MERGED], orderBy: {field: UPDATED_AT, direction: DESC}) {
              pageInfo { hasNextPage endCursor }
              nodes { number title createdAt closedAt mergedAt headRefName isCrossRepository additions deletions
                closingIssuesReferences(first: 50) { nodes { number repository { nameWithOwner } } }
              }
            }
          }
        }
        """;

    internal async Task<Project> Sync(string name, CancellationToken cancellation = default)
    {
        var project = Repository(name);
        if (project.Length == 0) throw new InvalidDataException("Enter a GitHub repository as owner/repo.");
        if (!syncing.TryAdd(project, 0)) throw new InvalidOperationException("This repository is already syncing.");
        try
        {
            var parts = project.Split('/');
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            var pullTask = Request(["graphql", "--paginate", "--slurp", "-f", "query=" + PullQuery, "-f", "owner=" + parts[0], "-f", "name=" + parts[1]], timeout.Token);
            var issueTask = Request(["--paginate", "--slurp", $"repos/{project}/issues?state=closed&per_page=100"], timeout.Token);
            await Task.WhenAll(pullTask, issueTask);
            var pulls = (await pullTask).List().SelectMany(page => page.Get("data").Get("repository").Get("pullRequests").List("nodes")).Select(p =>
                new Pull((int)p.Number("number").GetValueOrDefault(), p.Text("title") ?? "", p.Text("createdAt") ?? "", p.Text("closedAt") ?? "",
                    p.Text("mergedAt"), p.Text("headRefName") ?? "", p.True("isCrossRepository"), p.Number("additions").GetValueOrDefault(), p.Number("deletions").GetValueOrDefault(),
                    p.Get("closingIssuesReferences").List("nodes").Select(issue => new IssueRef((int)issue.Number("number").GetValueOrDefault(),
                        issue.Get("repository").Text("nameWithOwner")?.ToLowerInvariant() ?? project)).ToArray())).ToArray();
            var issues = (await issueTask).List().SelectMany(page => page.List()).Where(issue => !issue.Get("pull_request").Exists()).Select(issue =>
                new Issue((int)issue.Number("number").GetValueOrDefault(), issue.Text("title") ?? "", issue.Text("closed_at") ?? "")).ToArray();
            var record = new Project(project, pulls, issues, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            storage.SaveProject(record);
            return record;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new InvalidOperationException("GitHub sync timed out. Try syncing again.");
        }
        finally { syncing.TryRemove(project, out _); }
    }

    private static async Task<JsonElement> Request(IEnumerable<string> args, CancellationToken cancellation)
    {
        try
        {
            using var process = Processes.Start("gh", ["api", .. args]);
            using var stop = cancellation.Register(() => Processes.Kill(process));
            var output = process.StandardOutput.ReadToEndAsync(cancellation);
            var errors = process.StandardError.ReadToEndAsync(cancellation);
            await process.WaitForExitAsync(cancellation);
            await errors;
            if (process.ExitCode != 0) throw new InvalidOperationException("GitHub CLI could not read this repository. Check the repository name and gh auth status.");
            using var document = JsonDocument.Parse(await output);
            return document.RootElement.Clone();
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 2)
        {
            throw new InvalidOperationException("Install GitHub CLI to sync this repository.");
        }
        catch (Win32Exception)
        {
            throw new InvalidOperationException("This process could not launch GitHub CLI.");
        }
    }
}
