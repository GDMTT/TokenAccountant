# Token Accountant design

Token Accountant is a local dashboard for reviewing AI usage and the repository work associated with it. It reads provider history, accepts telemetry and test reports, and joins that information with closed GitHub pull requests and issues. The app keeps the data needed for reporting in a local SQLite file.

This document describes the current implementation and records the reasons and trade-offs behind its main design decisions. The [README](../README.md) covers installation, daily use, and the version 1 import format. Provider APIs, CLI versions, and proposals for expanding collection are documented in [metrics research](metrics-research.md).

## Scope

- Track reported input, output, total, and reasoning tokens by provider, project, session, turn, model, and effort level.
- Show session duration, timed turns, model latency, and reported thinking time as separate measures.
- Break down skills, tools, and agents by recorded activity, with estimates marked where attribution relies on the surrounding turn.
- Report closed PRs, closed issues, PR diff line counts, linked sessions and turns, and imported test outcomes.
- Provide date, provider, and project filters with clickable chart and table drill-downs.

The deployment model is one user running one local process. Available metrics depend on provider logs and user-supplied imports. GitHub sync reads repository records through the user's existing GitHub CLI login.

## Architecture

```mermaid
flowchart LR
    Browser["Local browser"]
    Dashboard["ASP.NET Core and Razor dashboard"]
    Forms["Browser forms and local JSON API"]
    Scanner["Background scanner"]
    Providers["Provider readers"]
    History["Local provider history"]
    Imports["Telemetry and JUnit import readers"]
    GitHub["GitHub sync through gh"]
    Remote["GitHub repository"]
    Store["Storage and cached snapshot"]
    SQLite[("Local SQLite database")]
    Reports["Report calculations"]

    Browser -->|GET reports and drill-downs| Dashboard
    Browser -->|POST imports and settings| Forms
    History --> Providers --> Scanner --> Store
    Forms -->|Refresh| Scanner
    Forms --> Imports --> Store
    Forms --> GitHub
    GitHub -->|Read PRs and issues| Remote
    GitHub --> Store
    Forms -->|PR links and workspace mappings| Store
    Store <--> SQLite
    Dashboard --> Reports
    Reports -->|Read normalized snapshot| Store
```

| Component | Responsibility | Implementation |
| --- | --- | --- |
| Host | Configures the loopback listener, services, request checks, static assets, and JSON routes. | [Program.cs](../Program.cs) |
| Dashboard | Renders cards, charts, data sources, and drill-downs from server-side state and URL parameters. | [Dashboard.razor](../Components/Dashboard.razor), [Dashboard.razor.cs](../Components/Dashboard.razor.cs), [Dashboard.Details.cs](../Components/Dashboard.Details.cs), [Dashboard.Tables.cs](../Components/Dashboard.Tables.cs) |
| Browser forms | Validates submissions and handles refresh, imports, repository sync, manual links, and workspace mappings. | [Forms.cs](../Forms.cs) |
| Scanner and provider readers | Discover local history and normalize provider-specific records. | [Storage.cs](../Storage.cs), [Providers.cs](../Providers.cs), [Antigravity.cs](../Antigravity.cs) |
| Import readers | Normalize version 1 telemetry, ChatGPT exports, OpenTelemetry trace JSON, and JUnit XML. | [Imports.cs](../Imports.cs) |
| GitHub sync | Fetches closed and merged PRs, their closing issue references, and closed issues. | [GitHub.cs](../GitHub.cs) |
| Storage | Writes normalized records, retains source fingerprints, and builds a cached snapshot. | [Storage.cs](../Storage.cs), [Sqlite.cs](../Sqlite.cs) |
| Reporting | Defines period scoping, totals, skill attribution, and PR joins. | [Domain.cs](../Domain.cs), [Reports.cs](../Reports.cs) |

### Dashboard requests

Razor renders each report on the server. Navigation, filters, and drill-downs use ordinary links and form submissions. The six views are Overview, Sessions, Projects, Skills & Tools, Models & Thinking, and Data Sources. Each chart bar opens a breakdown for the selected bucket. Session details expose turns and model calls, and project details link individual PRs and issues to associated activity.

`period`, `from`, `to`, `provider`, `project`, `metric`, and `rows` carry the visible report state. The `detail` parameter is a Base64 URL-encoded JSON selector containing a detail type and identifiers. The server resolves those identifiers against the local snapshot. Its encoding serves URL transport. Access is governed by the local host boundary.

Browser writes go through `POST /forms/{operation}`. Forms use antiforgery validation and redirect back to a local dashboard URL with a result message. Local JSON clients can use `GET /api/data`, `GET /api/status`, and `POST /api/{refresh,import,sync,link,alias}`. JUnit upload uses the browser form.

## Data ingestion

### Local history scan

1. The hosted scanner starts a scan at launch and checks again every minute while the process runs. The Refresh action can start a scan on demand. A guard allows one scan at a time.
2. The scanner walks configured provider directories, with a recursion limit and reparse points excluded. It fingerprints each source by parser version, file size, and modification time. A SQLite write-ahead log, when present, contributes its size and modification time.
3. When a fingerprint changes, a provider reader reparses the file and writes the normalized session and new fingerprint together. JSONL readers stream records and skip malformed lines, including an incomplete line from an active writer. An uncompressed Codex file takes precedence over a compressed copy at the same path.
4. A file read failure increments the provider's error count. A previously recorded session remains available, and the next scan can retry because the failed fingerprint was never saved. Scans leave cached rows in place when their source files disappear.
5. The Data Sources view reports files found and read errors. The browser Refresh action waits up to five seconds before returning to the report. A long scan can still be running when the response renders.

### Provider adapters

| Source | Discovery and normalization |
| --- | --- |
| Codex | Reads rollout and archived history under `CODEX_HOME` or `~/.codex`. Prefers per-response usage, deduplicates response IDs, and uses cumulative token deltas as a fallback for turns without per-response usage. Captures turn context, model effort, and tool, skill, or agent records when present. Compressed archives use the optional `zstd` command. |
| GitHub Copilot | Reads `events.jsonl` under the Copilot session-state directory. Prefers the provider accounting stream when populated, with diagnostic model calls as a fallback. Deduplicates events and calls when stable identifiers are available. Top-level user messages count as turns. Assistant-only background activity can appear without increasing the human turn count. |
| Claude Code | Reads project and subagent JSONL under `CLAUDE_CONFIG_DIR` or `~/.claude`. Coalesces streamed assistant records by message identity and includes reported cache creation and cache reads in input totals. Tool results can supply status, timing, and a child agent identifier. |
| Antigravity | Reads SQLite conversations under the Antigravity, CLI, IDE, and Insiders directories in `~/.gemini`. Decodes selected protobuf fields for turns, tool calls, model identity, and usage. When read-only SQLite access fails with a qualifying file-access error, it retries against the committed database snapshot. Recent WAL frames can be absent in this fallback. |
| ChatGPT | Imports conversation export JSON. Uses the active conversation branch, falling back to the most recent leaf when necessary. Tracks visible user, assistant, and tool metadata. Token and effort fields appear when they are present in the export. |
| OpenTelemetry traces | Imports JSON with `resourceSpans`. Identifies supported providers by service name, associates spans by conversation ID, session ID, or trace ID, and uses model-call spans for usage. Captures top-level agent invocation timing and selected tool, skill, or nested-agent spans. |

Provider parsers record selected metadata from source files. Differences in provider versions, retention, export formats, and instrumentation affect coverage. The Data Sources view helps diagnose those differences.

### User imports and repository sync

- **Version 1 telemetry JSON** accepts sessions and test runs. A session carries a provider and ID with timestamps, turns, calls, and activity. The import can include usage or timing measurements unavailable in automatic scans.
- **JSON batch import** parses every selected file before saving. One transaction writes all normalized sessions and test runs for the submission. An invalid file aborts the batch.
- **JUnit XML** counts testcase outcomes where individual cases exist and uses leaf-suite summaries otherwise. Failures and errors both count as failed. The report time comes from the entered time, the XML timestamp, or the import time. A normalized run ID combines the filename with a prefix of its SHA-256 digest. The number of newly created test cases comes from the operator or a telemetry import.
- **GitHub sync** uses paginated `gh api` calls. GraphQL supplies closed and merged PRs and their closing issue references. REST supplies closed issues and removes PR entries from the issue response. A successful sync replaces the repository snapshot. A failed request leaves the previous snapshot available. One sync per repository can run at a time, with a two-minute timeout.

## Data model and persistence

The main record is a `Session` keyed by `provider:id`. It owns turns, model calls, and activity. Turns hold start and end times and a flag indicating whether they count as human turns. Model calls carry usage, model name, effort, and any reported timing. Activity records describe skills, tools, and agents. A session or activity can refer to a child or parent session using provider-local IDs.

Projects store the latest GitHub repository snapshot, including PRs, issues, and a sync timestamp. Test runs are separate records with outcome counts and optional PR or issue numbers. A PR can reference closing issues by repository and issue number, including references across repositories.

| SQLite table | Key | Contents |
| --- | --- | --- |
| `local_sessions` | Source path | Source fingerprint, modification time, session key, and normalized JSON. Keeps the importer's last successful result for each file. |
| `imports` | `provider:id` | Explicitly imported session JSON. |
| `projects` | Lowercase `owner/repo` | Complete latest GitHub snapshot for that repository. |
| `test_runs` | `project:id` | Test outcome counts, timestamp, repository, and optional PR and issue references. |
| `links` | Session key, repository, PR number | Explicit session-to-PR attribution. |
| `aliases` | Workspace path | User-supplied mapping from a local project path to a repository. Lookup is case-insensitive. |

When reading a snapshot, storage picks the newest usable local row for each session key. An explicit import with the same key takes precedence and replaces the session as a whole. Re-importing the same test run ID replaces its record within that project. Distinct runs require distinct IDs. Storage also resolves workspace aliases and fills missing child project or branch metadata from an available parent.

SQLite uses WAL mode and parameterized statements. The storage lock serializes writes and cached snapshot construction within the process. Each successful write invalidates the in-memory snapshot, which the next reader rebuilds. The application reuses the previous SQLite schema. Its JSON reader also accepts legacy fractional numeric telemetry and converts it to integer values. Provider source files remain separate from the application database.

## Reporting rules

### Time and usage

| Measure | Rule |
| --- | --- |
| Report period | Buckets use the host's local calendar. Stored times use Unix milliseconds. Period start is inclusive and period end is exclusive. A custom through-date includes the whole selected day. |
| Sent and received tokens | Use reported input and output values. Input includes cached tokens where the adapter has the required fields. A supplied total wins. With no supplied total, either available side can contribute to a calculated total. Unsplit usage is visible in token charts. |
| Reasoning tokens | Display the provider's reported reasoning count separately. The number is already covered by reported output where the provider includes it there. |
| Thinking time and latency | Thinking time uses explicit provider or imported measurements. Model latency is a separate field. A missing thinking duration appears as a dash. |
| Session time | Calculate wall-clock overlap between the recorded session span and the selected period. Summing session spans can include idle time and overlapping sessions. |
| Turns and turn time | Count turns marked as human turns and attribute them to the bucket containing their start, when known. Average turn time uses turns with both endpoints. The turn-time chart sums their durations. |
| Missing values | A dash means the measure is unavailable. An aggregate sums the values that exist, so partial provider coverage can produce a partial total. An explicit zero remains zero. |

The default date range is the last 30 days. The chart uses daily buckets for up to 32 days, weekly buckets for ranges up to 224 days, and wider buckets for longer ranges. Calls and activity are bucketed by their timestamp, with the session end as a fallback. Model reports group calls by provider, model, and effort. Missing model or effort values appear as `Unreported`.

### Skills, tools, and agents

Reported activity measurements take precedence where available. For skill uses with missing usage, the report assigns a model call to the most recent skill activated at or before that call in the same turn. A call contributes to at most one estimated skill use. The UI marks estimated skill usage with `≈`.

When a skill has a timestamp and no reported duration, the estimate ends at the next activation in the same turn or at the turn end, whichever comes first when both are present. A duration remains unavailable when both bounds are missing. Tool timing and status depend on the provider's execution records. An agent linked to a recorded child session can show the child's model usage and use the child's elapsed time when the invocation has no reported duration. Activity breakdowns describe portions of recorded session usage. The overall token total comes from model calls.

### Pull requests, issues, and tests

1. **Manual attribution.** Explicit links identify specific sessions and take precedence over branch matching. An explicit link can include work that started before a PR opened. The operator is responsible for the association.
2. **Automatic attribution.** The session's mapped repository and branch must match a non-fork PR whose head branch is unique among the repository's synced PRs. The session must start between PR creation and closure. A session already linked manually is excluded from automatic branch matching.
3. **Child activity.** A linked parent can bring in child sessions that started through closure. The session count refers to root sessions. Turn counts include eligible human turns with a start at or before closure. The PR detail scopes model calls and activity through closure.
4. **PR and issue totals.** PR counts include closed and merged PRs, and lines added come from their GitHub diffs. Diff additions can include documentation, generated files, and human work. Issue counts come from the synced closed-issue records.
5. **Test results.** PR detail includes runs linked to the PR or a closing issue through the PR cutoff. Issue detail includes runs linked to that issue or its related PRs through the issue cutoff. Aggregates count executions across runs. A test that fails and passes on a retry contributes one result to each outcome.

The project filter applies to repository totals and session data. The provider filter applies to session and usage reports. Closed issues, PRs, lines, and test results at repository level describe repository activity regardless of provider.

## Local operation and security

- Kestrel listens on IPv4 loopback, with port `4719` by default. The host check accepts `localhost` and `127.0.0.1`. If the request supplies an `Origin` header, the app requires a matching origin.
- Browser writes validate antiforgery tokens before reading form values. Data protection keys are process-local. After a restart, reload an already-open form to get a fresh token. The JSON API serves the same trusted local clients and relies on the listener and request checks.
- The app limits request bodies to 64 MiB and JSON form uploads to 20 files. JUnit XML rejects document type declarations and disables external entity resolution. Repository names are validated and passed to `gh` as separate process arguments.
- SQLite stores operational metadata such as workspace paths, repository names, timestamps, activity names, and GitHub titles. The provider readers omit prompt and response bodies. GitHub authentication stays with `gh`. The application data directory is covered by the repository's ignore rules.
- The app assumes the operating system restricts access to the user's local process and data directory. Other processes with local access can interact with the server or read the database if their OS permissions allow it.

| Setting | Behavior |
| --- | --- |
| `TOKEN_ACCOUNTANT_PORT` | Overrides the loopback port. The PowerShell launcher also accepts `-Port`. |
| `TOKEN_ACCOUNTANT_DATA` | Selects the directory that holds `telemetry.sqlite`. The default is `.data/` under the application content root. The launcher also accepts `-DataDirectory`. |
| `TOKEN_ACCOUNTANT_NO_SCAN=1` | Disables provider scanning for isolated runs. |
| `CODEX_HOME`, `CLAUDE_CONFIG_DIR`, `COPILOT_HOME` | Override the corresponding provider history roots. Copilot also honors `XDG_CONFIG_HOME` when `COPILOT_HOME` is unset. |

## Build and verification

`TokenAccountant.slnx` includes the application and an executable unit-test project. The test program uses fixtures and temporary SQLite data, reports pass or fail for each case, and exits with a nonzero status when a test fails. It covers the core parsing, deduplication, attribution, import, and storage rules. The suite runs without a GitHub login or live provider history.

| Task | Entry point |
| --- | --- |
| Build both projects | `./Build-TokenAccountant.ps1` or `dotnet build TokenAccountant.slnx` |
| Start the local dashboard | `./Start-TokenAccountant.ps1` |
| Run the executable unit tests | `./Test-TokenAccountant.ps1` |
| Verify a previously built Release build | `./Test-TokenAccountant.ps1 -Configuration Release -NoBuild` |
| Run hosted CI | The [GitHub Actions workflow](../.github/workflows/ci.yml) restores, builds in Release, and runs the PowerShell test script on Windows with .NET 10. Its push and PR filters cover `main` and `dev`. |

## Design decisions

The following decisions describe the choices embodied in the current implementation and their consequences.

| ID | Decision | Rationale and trade-offs |
| --- | --- | --- |
| DD-01 | Use C# on .NET 10 with PowerShell entry points. | The application follows the requested stack. Web hosting, JSON, XML, and testing utilities use the .NET runtime. Users install the .NET SDK and PowerShell to build from source. |
| DD-02 | Render the dashboard on the server and keep filters in the URL. | The app uses a single runtime and supports shareable local navigation within a checkout. Each report action makes a new HTTP request. Forms and drill-downs can be tested with ordinary HTTP requests. |
| DD-03 | Keep normalized data in a local SQLite file and preserve the existing schema. | The app retains usage history, imports, mappings, and links across restarts. A small native wrapper uses the platform SQLite library. JSON payloads allow provider-specific fields to remain optional, while in-memory reporting bears the cost of materializing the snapshot. |
| DD-04 | Scan provider history with fingerprints and support file imports alongside it. | Existing logs supply historical data without changing how the tools run. Fingerprints skip files that have stayed the same. Changed files are parsed again in full, and explicit imports can override a provider session when a more complete record is available. |
| DD-05 | Preserve the distinction between reported, estimated, and missing measurements. | Usage totals come from recorded model calls. Skill estimates stay visible as estimates, and latency remains distinct from thinking time. Users can compare values with the limits of their source data in view. |
| DD-06 | Use explicit PR links and a conservative automatic branch match. | Stronger evidence takes precedence. Reused branch names, PRs from forks, and work predating PR creation can make an automatic match ambiguous. Operators can link those sessions manually. |
| DD-07 | Use `gh` for repository sync and import test results separately. | GitHub CLI handles credentials and repository reads. JUnit and version 1 imports let the app accept test counts from different systems. Repository metrics refresh on demand, and test coverage follows the reports supplied by the user. |
| DD-08 | Run a Windows build and the PowerShell test runner in CI. | The hosted job checks the primary Windows deployment path and native SQLite access under .NET 10. Fixture-driven tests keep the job independent of personal logs and GitHub credentials. |

## Current constraints

| Area | Consequence |
| --- | --- |
| Provider coverage | Fields can be absent or change with provider versions. Missing reasoning time, agent links, or effort levels stay visible as gaps in the report. |
| Retention | Local rows survive missing or removed provider files. The application has no automatic purge or retention policy. |
| Scale | Dashboard requests aggregate an in-memory snapshot, and changed log files are reread. Parsing time and memory use grow with the history stored on the machine. |
| Time zones | The shared timestamp parser interprets strings without an offset as UTC. This applies to manually entered JUnit run times, while dashboard dates display in the host's local time zone. |
| Engineering attribution | PR links reflect repository, branch, timestamps, or operator input. GitHub diffs measure all additions on the PR. Test results must be imported for case-level reporting. |
| Deployment | The documented and automated build targets Windows. The native wrapper also resolves SQLite library names for macOS and Linux, while hosted CI currently verifies Windows. |
