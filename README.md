# roslyn-navigator

An MCP server that gives coding agents **semantic** navigation over a C# solution, backed by Roslyn's real compiler model instead of text search.

`grep` finds strings. Roslyn finds symbols. Asking "who calls `CreateAsync`?" with text search returns every comment, string literal, and unrelated overload in the tree; this server resolves the actual method symbol and returns its real callers, with file and line.

## Why

Agents burn tokens reading whole files to answer questions the compiler already knows the answer to. Each tool here replaces a read-and-scan loop with one call, and returns a compact column-oriented payload (`{h:[...headers], r:[[...rows]], n:count}`) rather than prose, so results stay cheap in context.

## Tools

| Tool | Answers | Key params |
| --- | --- | --- |
| `find_symbol` | Where is this **defined**? All declarations, overloads, partials. | `name`, `kind` |
| `search_symbols` | Fuzzy name search, ranked exact > prefix > camelCase-token > substring. | `query`, `kind`, `maxResults` |
| `find_references` | Where is this **used**? With reference kind (invocation, inheritance, instantiation, parameter, type-argument, usage). | `symbolName`, `file`, `line`, `maxResults` |
| `find_callers` | Who calls this method? Direct callers only — impact analysis. | `methodName`, `className` |
| `find_implementations` | What implements this interface / derives from this base? Includes indirect inheritance. | `interfaceName` |
| `get_type_hierarchy` | Base chain, implemented interfaces, and derived types in one call. | `typeName` |
| `get_public_api` | A type's public surface without reading the source file. | `typeName` |
| `enclosing_member` | Which member contains these lines? Turns `find_references` hits (file+line only) into something `find_callers` can walk. Lines are batched per file. | `file`, `lines` |

File paths are relativized to the solution directory.

## How a solution is loaded

There is **no persisted index**. The server opens the solution into an in-memory `MSBuildWorkspace` and queries Roslyn's live semantic model.

1. **Solution path** comes from `--solution <path>` (or `-s`) at startup. One server process serves one solution — there is no runtime "attach codebase" tool.
2. **MSBuildLocator** runs before any Roslyn type loads, so `MSBuildWorkspace` can resolve the SDK. `RegisterDefaults()` picks the highest installed SDK, which loads both `net8.0` and `net10.0` projects via downlevel targeting packs.
3. **Loading happens in the background** (`WorkspaceInitializer`), so the MCP server accepts connections immediately. Until the load finishes, every tool returns a `Loading` status instead of blocking. A load failure is reported as status rather than crashing the server.
4. **Compilation strategy is size-gated**: ≤50 projects are warmed eagerly (parallelism 4); above that, compilations are built on demand and held in an LRU cache of 40.
5. **Non-fatal MSBuild/NuGet diagnostics** (e.g. `NU1605` downgrades in a mixed-TFM solution) are counted and logged at `Debug`, never surfaced as errors — they do not stop projects from loading.

### Staying current

No `FileSystemWatcher` — watching a large tree exhausts inotify handles. Instead, every tool call triggers an on-demand refresh, gated by a 3-second cooldown:

- a changed `.csproj` triggers a **full solution reload**;
- a changed `.cs` file has its text re-applied and its project's compilation evicted;
- **added or deleted files require a server restart.**

## Build and run

```bash
dotnet build RoslynNavigator.csproj -c Release
```

Targets `net10.0`. Requires the .NET 10 SDK.

Register with an MCP client over stdio:

```json
{
  "mcpServers": {
    "roslyn-navigator": {
      "command": "roslyn-navigator",
      "args": ["--solution", "C:\\path\\to\\Your.slnx"]
    }
  }
}
```

All logging goes to **stderr**. stdout is the JSON-RPC channel — a single stray `Console.WriteLine` corrupts the protocol stream.

## CLI mode

The same tools are reachable without MCP, for scripts that need deterministic,
repeatable lookups. A recognised verb as the first argument selects the CLI;
with no verb the process is the MCP server exactly as before.

Loading a large solution costs minutes, so the CLI is **batch-first**: one
process, one workspace load, a whole request stream.

```bash
roslyn-navigator batch --solution C:\path\to\Your.slnx --in reqs.jsonl --out res.jsonl
```

`--in` defaults to stdin and `--out` to stdout. One JSON-Lines request per line:

```json
{"id":"1","tool":"find_references","args":{"symbolName":"ClientBook","maxResults":50}}
```

and one response per request, in order:

```json
{"id":"1","ok":true,"result":{"h":["kind","file","line"],"r":[["invocation","...",97]],"n":1}}
{"id":"2","ok":false,"error":"unknown tool 'bogus'"}
```

A failed request never kills the batch. `args` keys are the tool's parameter
names (see the table above), matched case-insensitively; omitted optional
parameters take their declared defaults.

For manual use there is a single-shot form, which pays the full load for one
query:

```bash
roslyn-navigator find-references --symbolName ClientBook
```

Tool names accept both the `find_references` and `find-references` spellings.
`roslyn-navigator --help` prints usage; `roslyn-navigator selftest` checks tool
discovery, argument binding and dispatch without loading a solution.

Exit codes: `0` all ok · `1` workspace load failed · `2` one or more requests failed.

### Deployment note

MSBuildLocator rules out a single-file binary, and a live MCP instance holds a lock on the source `bin`, so `dotnet publish` straight over a running server fails. Deploy by stopping running instances, building, then copying the framework-dependent output to the path your MCP config points at.

## Known wart

Tool descriptions and the default solution path are hardcoded to one internal solution. Pass `--solution` to point the server anywhere; the descriptions are cosmetic and do not affect resolution.
