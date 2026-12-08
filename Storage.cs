using System.Text.Json;
using static TokenAccountant.Values;

namespace TokenAccountant;

internal sealed class Storage
{
    private readonly object gate = new();
    private readonly string path;
    private Snapshot? cached;

    public Storage(IHostEnvironment environment)
    {
        var directory = Environment.GetEnvironmentVariable("TOKEN_ACCOUNTANT_DATA");
        directory = Path.GetFullPath(string.IsNullOrWhiteSpace(directory) ? Path.Combine(environment.ContentRootPath, ".data") : directory);
        Directory.CreateDirectory(directory);
        path = Path.Combine(directory, "telemetry.sqlite");
        using var db = new Sqlite(path);
        db.Execute("PRAGMA journal_mode = WAL");
        db.Execute("CREATE TABLE IF NOT EXISTS local_sessions (path TEXT PRIMARY KEY, stamp TEXT, modified REAL, id TEXT, data TEXT)");
        db.Execute("CREATE TABLE IF NOT EXISTS imports (id TEXT PRIMARY KEY, data TEXT)");
        db.Execute("CREATE TABLE IF NOT EXISTS projects (id TEXT PRIMARY KEY, data TEXT)");
        db.Execute("CREATE TABLE IF NOT EXISTS test_runs (id TEXT PRIMARY KEY, data TEXT)");
        db.Execute("CREATE TABLE IF NOT EXISTS links (session TEXT, project TEXT, pr INTEGER, PRIMARY KEY(session, project, pr))");
        db.Execute("CREATE TABLE IF NOT EXISTS aliases (path TEXT PRIMARY KEY, project TEXT)");
    }

    private static T Decode<T>(string value) => JsonSerializer.Deserialize<T>(value, Json) ?? throw new JsonException("The saved record is empty.");
    private static string Encode<T>(T value) => JsonSerializer.Serialize(value, Json);

    internal Snapshot Read()
    {
        lock (gate)
        {
            if (cached != null) return cached;
            using var db = new Sqlite(path);
            Dictionary<string, Session> sessions = [];
            foreach (var row in db.Query("SELECT id, data FROM local_sessions ORDER BY modified DESC, path", row => (Id: row.Text(0), Data: row.Text(1))))
            {
                if (sessions.ContainsKey(row.Id)) continue;
                var session = Decode<Session>(row.Data);
                if (session.HasData) sessions[row.Id] = session;
            }
            foreach (var row in db.Query("SELECT id, data FROM imports", row => (Id: row.Text(0), Data: row.Text(1))))
                sessions[row.Id] = Decode<Session>(row.Data);
            var aliases = db.Query("SELECT path, project FROM aliases ORDER BY rowid", row => new Alias(row.Text(0), row.Text(1))).ToArray();
            var paths = aliases.GroupBy(alias => alias.Path, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Last().Project, StringComparer.OrdinalIgnoreCase);
            foreach (var session in sessions.Values)
            {
                if (paths.TryGetValue(session.Project, out var mapped)) session.Project = mapped;
                if (session.Parent is { } parentId && sessions.TryGetValue(session.Provider + ":" + parentId, out var parent))
                {
                    if (session.Project.Length == 0) session.Project = paths.GetValueOrDefault(parent.Project) ?? parent.Project;
                    if (session.Branch.Length == 0) session.Branch = parent.Branch;
                }
            }
            cached = new(sessions.Values.Where(s => s.HasData).ToArray(),
                db.Query("SELECT data FROM projects", row => Decode<Project>(row.Text(0))).ToArray(),
                db.Query("SELECT data FROM test_runs", row => Decode<TestRun>(row.Text(0))).ToArray(),
                db.Query("SELECT session, project, pr FROM links", row => new Link(row.Text(0), row.Text(1), (int)row.Integer(2))).ToArray(), aliases);
            return cached;
        }
    }

    internal bool IsCurrent(string source, string stamp)
    {
        using var db = new Sqlite(path);
        return db.Query("SELECT stamp FROM local_sessions WHERE path = ?", row => row.Text(0), source).FirstOrDefault() == stamp;
    }

    internal void SaveLocal(string source, string stamp, long modified, Session session) =>
        Write(db => db.Execute("INSERT OR REPLACE INTO local_sessions VALUES (?, ?, ?, ?, ?)", source, stamp, modified, session.Key, Encode(session)));

    internal void SaveImport(ImportData records) => Write(db =>
    {
        db.Execute("BEGIN IMMEDIATE");
        try
        {
            foreach (var session in records.Sessions) db.Execute("INSERT OR REPLACE INTO imports VALUES (?, ?)", session.Key, Encode(session));
            foreach (var run in records.Runs) db.Execute("INSERT OR REPLACE INTO test_runs VALUES (?, ?)", run.Project + ":" + run.Id, Encode(run));
            db.Execute("COMMIT");
        }
        catch
        {
            db.Execute("ROLLBACK");
            throw;
        }
    });

    internal void SaveProject(Project project) =>
        Write(db => db.Execute("INSERT OR REPLACE INTO projects VALUES (?, ?)", project.ProjectName, Encode(project)));

    internal void SaveLink(Link link, bool remove = false) => Write(db => db.Execute(remove ?
        "DELETE FROM links WHERE session = ? AND project = ? AND pr = ?" : "INSERT OR IGNORE INTO links VALUES (?, ?, ?)", link.Session, link.Project, link.Pr));

    internal void SaveAlias(Alias alias) => Write(db =>
    {
        var key = db.Query("SELECT path FROM aliases WHERE path = ? COLLATE NOCASE ORDER BY rowid DESC LIMIT 1",
            row => row.Text(0), alias.Path).FirstOrDefault() ?? alias.Path;
        db.Execute("INSERT OR REPLACE INTO aliases VALUES (?, ?)", key, alias.Project);
    });

    private void Write(Action<Sqlite> action)
    {
        lock (gate)
        {
            using var db = new Sqlite(path);
            action(db);
            cached = null;
        }
    }
}

public sealed record SourceStatus(int Found, int Updated, int Errors);
public sealed record ScanStatus(bool Scanning, long? LastScan, long? LastChanged, Dictionary<string, SourceStatus> Sources, string Error);

internal sealed class Scanner(Storage storage, ILogger<Scanner> logger) : BackgroundService
{
    private readonly object gate = new();
    private ScanStatus state = new(false, null, null, [], "");
    internal ScanStatus Status { get { lock (gate) return state; } }
    private CancellationToken stopping;

    internal void Refresh()
    {
        if (Environment.GetEnvironmentVariable("TOKEN_ACCOUNTANT_NO_SCAN") == "1" || stopping.IsCancellationRequested) return;
        lock (gate)
        {
            if (state.Scanning) return;
            state = state with { Scanning = true, Error = "" };
        }
        _ = Task.Run(Scan);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        stopping = stoppingToken;
        Refresh();
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(stoppingToken)) Refresh();
    }

    private void Scan()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string Make(string env, string folder, params string[] parts) =>
            Path.Combine([Environment.GetEnvironmentVariable(env) ?? Path.Combine(home, folder), .. parts]);
        var sources = new (string Provider, string[] Roots, string Pattern)[]
        {
            ("codex", [Make("CODEX_HOME", ".codex", "sessions"), Make("CODEX_HOME", ".codex", "archived_sessions")], "rollout-*.jsonl*"),
            ("claude", [Make("CLAUDE_CONFIG_DIR", ".claude", "projects")], "*.jsonl"),
            ("copilot", [Path.Combine(Environment.GetEnvironmentVariable("COPILOT_HOME") ??
                Path.Combine(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") ?? home, ".copilot"), "session-state")], "events.jsonl"),
            ("antigravity", new[] {"antigravity", "antigravity-cli", "antigravity-ide", "antigravity-insiders"}
                .Select(name => Path.Combine(home, ".gemini", name, "conversations")).ToArray(), "*.db")
        };
        try
        {
            foreach (var (provider, roots, pattern) in sources)
            {
                int found = 0, updated = 0, errors = 0;
                foreach (var root in roots.Where(Directory.Exists))
                {
                    try
                    {
                        foreach (var file in Directory.EnumerateFiles(root, pattern, new EnumerationOptions
                        {
                            RecurseSubdirectories = true, MaxRecursionDepth = 10, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint
                        }))
                        {
                            stopping.ThrowIfCancellationRequested();
                            if (provider == "codex" && !(file.EndsWith(".jsonl") || file.EndsWith(".jsonl.zst"))) continue;
                            if (file.EndsWith(".zst") && File.Exists(file[..^4])) continue;
                            found++;
                            try
                            {
                                var info = new FileInfo(file);
                                var wal = new FileInfo(file + "-wal");
                                var stamp = $"csharp-1:{info.Length}:{info.LastWriteTimeUtc.Ticks}:{(wal.Exists ? wal.Length + ":" + wal.LastWriteTimeUtc.Ticks : "")}";
                                if (storage.IsCurrent(file, stamp)) continue;
                                var session = Providers.Read(provider, file, stopping);
                                storage.SaveLocal(file, stamp, new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds(), session);
                                updated++;
                            }
                            catch (Exception error) when (error is not OperationCanceledException)
                            {
                                errors++;
                                logger.LogDebug("A {Provider} history file could not be read ({Type}).", provider, error.GetType().Name);
                            }
                        }
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { errors++; }
                }
                lock (gate)
                {
                    state = state with
                    {
                        Sources = new(state.Sources) { [provider] = new(found, updated, errors) },
                        LastChanged = updated > 0 ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() : state.LastChanged
                    };
                }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch (Exception error)
        {
            logger.LogWarning("Local history scan stopped early ({Type}).", error.GetType().Name);
            lock (gate) state = state with { Error = "The local scan stopped early. Refresh to retry." };
        }
        finally
        {
            lock (gate) state = state with { Scanning = false, LastScan = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
        }
    }
}
