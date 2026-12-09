# Token Accountant

Token Accountant is a local dashboard for AI usage and repository work. The application and server-rendered dashboard are written in C# and Razor on ASP.NET Core. The launcher and test runner are PowerShell scripts. Install the .NET 10 SDK and PowerShell. On Windows the application uses the operating system's SQLite library.

```powershell
./Start-TokenAccountant.ps1
```

Open [http://127.0.0.1:4719](http://127.0.0.1:4719). The first scan may take a few seconds. The server checks for changes every minute while it runs. Use **Refresh** for an on-demand scan and to load the latest available history. Set the filters and select **Apply filters**, then click a chart bar, provider, or table entry to drill down.

The C# application reads the existing `.data/telemetry.sqlite` database in place, including saved imports, repositories, and links. Stop any earlier Token Accountant process listening on port 4719 before starting the C# version.

For architecture, reporting rules, and design decisions, see the [application design](docs/design.md).

## Data sources

| Source | Coverage |
| --- | --- |
| Codex | Local rollout and archived history under `CODEX_HOME` or `~/.codex`. Reading `.jsonl.zst` archives requires the optional `zstd` command on PATH. |
| GitHub Copilot | CLI and app history under `COPILOT_HOME` or `~/.copilot/session-state`. For VS Code sessions outside this history, import an OTLP HTTP/JSON trace export with `resourceSpans`. |
| Claude Code | Project and subagent JSONL history under `CLAUDE_CONFIG_DIR` or `~/.claude`. |
| Antigravity | SQLite conversations under the Antigravity, CLI, IDE, and Insiders folders in `~/.gemini`. When read-only WAL access is restricted, the scan reads committed snapshots. |
| ChatGPT | Import the `conversations.json` file or numbered conversation files from your data export. The app uses the active branch and records timing, models, and usage fields present in the export. |

To report GitHub work, use **Data sources → GitHub repositories** and sync an `owner/repo` with an authenticated `gh` CLI. Sync records closed issues, closed and merged pull requests, and PR diff statistics. If a session shows a local workspace path, open its details to map the workspace to a repository. Session and turn counts for PRs use manual links or a unique matching repository branch and a session start between PR creation and closure. Manually link sessions that started before the PR opened.

Import a JUnit XML report under **Data sources → Import test results** to track passed, failed, and skipped cases. Link the run to a PR or issue and enter the number of new test cases when known. Reports aggregate executions across runs, so a case that fails and later passes contributes one result to each total. PR and issue details show linked runs through closure. Lines added are GitHub PR diff lines and may include documentation, generated files, or human edits.

## How values are counted

- Sent means input tokens, including cached input where the provider reports it. Received means output tokens. Thinking tokens are shown separately as a subset of received tokens when the provider reports reasoning.
- Thinking time requires a reported duration. Session spans include elapsed time between recorded events, and timed turns are measured separately. Model latency has its own column. Overlapping session spans are summed.
- Skill tokens use reported per-use counts when available. An estimated count is assigned to the most recently activated skill in the same turn. When a skill has no reported duration, its observed activation window is marked approximate. Reported tool execution and agent timing appear in their own breakdowns.
- A dash means a measurement is missing. Aggregates add the values reported by their sources, which can cover a subset of activity. GitHub engineering figures use repository data. Provider filtering applies to the session and usage side of those reports.
- Normalized records are stored in `.data/telemetry.sqlite`. The launcher accepts `-DataDirectory` and `-Port`. The corresponding environment variables are `TOKEN_ACCOUNTANT_DATA` and `TOKEN_ACCOUNTANT_PORT`. Prompt bodies, response bodies, and raw tool arguments are excluded from the stored records.

## Import telemetry and test results

Import a version 1 JSON file from **Data sources**. Use ISO timestamps and milliseconds for durations. Set unavailable fields to `null` or omit them. The latest import for a provider and session ID takes precedence over earlier imports and matching local history. Use a stable test run ID to update a report, or distinct IDs for reruns.

```json
{
  "version": 1,
  "sessions": [{
    "id": "example-session",
    "provider": "codex",
    "project": "owner/repo",
    "branch": "feature/example",
    "start": "2026-12-08T00:00:00Z",
    "end": "2026-12-08T00:00:30Z",
    "turns": [{
      "id": "turn-1",
      "start": "2026-12-08T00:00:00Z",
      "end": "2026-12-08T00:00:30Z"
    }],
    "calls": [{
      "turn": "turn-1",
      "at": "2026-12-08T00:00:25Z",
      "model": "model-name",
      "effort": "high",
      "input": 2500,
      "output": 600,
      "reasoning": 200,
      "thinking": 3000,
      "duration": 8000
    }],
    "activity": [{
      "kind": "skill",
      "name": "example-skill",
      "turn": "turn-1",
      "at": "2026-12-08T00:00:10Z",
      "duration": 6000
    }]
  }],
  "testRuns": [{
    "id": "ci-123",
    "project": "owner/repo",
    "pr": 12,
    "issue": 7,
    "at": "2026-12-08T00:30:00Z",
    "passed": 19,
    "failed": 1,
    "skipped": 0,
    "created": 3
  }]
}
```

Provider IDs are `codex`, `copilot`, `claude`, `antigravity`, and `chatgpt`. Activity kinds are `skill`, `tool`, and `agent`. An activity can carry reported `input`, `output`, `total`, `duration`, and `status`. Agent activity can reference its child session by ID in `child`, and a child session can reference its root by ID in `parent`.

Run `./Build-TokenAccountant.ps1` to build the solution. Add `-Configuration Release` for a Release build.

Run `./Test-TokenAccountant.ps1` to verify provider parsing, token attribution, PR reporting, JUnit imports, and SQLite persistence.

## Format references

- [GitHub Copilot CLI local history](https://docs.github.com/en/copilot/reference/copilot-cli-reference/cli-config-dir-reference)
- [VS Code Copilot OpenTelemetry traces](https://code.visualstudio.com/docs/agents/guides/monitoring-agents)
- [ChatGPT data export](https://help.openai.com/en/articles/7260999-exporting-your-chatgpt-history-and-data)
- [Antigravity trajectory format](https://github.com/skillsynchq/txcript/blob/main/docs/formats/antigravity.md)
