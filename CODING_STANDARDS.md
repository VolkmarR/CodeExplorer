# Coding standards

Rules a reviewer or an analyzer cannot infer from the code itself. Formatting, naming and style are
enforced by `.editorconfig` and the compiler — they are deliberately absent here. Generic code
quality is also absent: assume the reader already knows that duplicated code and mysterious names
are bad.

Line endings: LF in the repository and CRLF in a Windows working tree, by `* text=auto` in
`.gitattributes`; `*.cmd` files are CRLF everywhere. `.editorconfig` sets no `end_of_line`, so an
editor keeps a file's ending and gives a new file its own default. oxfmt writes the ending the
checkout gave `web/vite.config.ts`, so a new web file in the other ending fails `vp check` until
`vp check --fix` converts it.

Read `GLOSSARY.md` for vocabulary and `docs/adr/` for the decisions these rules follow from.

## Dependencies

- Every library and its major version is decided in ADR-0004. A ticket adds no dependency on its
  own; if it needs one, the ADR changes first.
- Regex and glob matching run inside DuckDB (RE2 syntax, SQL `GLOB`). .NET `Regex` is for
  classifying a candidate line, never for filtering the candidate set.
- **Every Azure dependency has a local default chosen by absent configuration**: a folder instead
  of Blob Storage, the default Data Protection key ring, authentication off, no exporter. A plain
  `dotnet run` with an empty `appsettings` must come up as a complete, offline, unauthenticated
  server. Nothing may require Azure to start.

## Layout

- Three C# projects: `CodeExplorer` (host, endpoints, storage, MCP tools), `CodeExplorer.McpProxy`
  (the stdio proxy the evaluation package gives Claude Desktop) and `CodeExplorer.Tests`. The proxy
  references neither the server nor any package, only the base class library: its stdout is the
  protocol stream, and it ships as one trimmed file. It is no module of the server, and its tests sit
  in `CodeExplorer.Tests/McpProxy/` because they drive it against the in-process server. The web app
  is `web/`, a Vite+ build into `CodeExplorer/wwwroot`, and stays out of the solution file.
- **Modular monolith (ADR-0005).** Inside the host, one folder per module, named after the concept
  in `GLOSSARY.md` it owns: `Control/` (projects, repositories, credentials), `Git/` (local copies),
  `Index/`, `Reading/` (how an index is read: the reader, the shared statements and the row records
  every reading module is handed), `Search/`, `Refresh/`, `Operator/`, `Language/` (what a file is
  written in, and everything that follows from it — ADR-0008). Folders follow the module boundary, never the
  ticket or the endpoint; a refresh touches `Refresh/`, not a folder per endpoint. Each folder is its
  own namespace (`CodeExplorer.Search` for `Search/`), so crossing a module is a `using`, and a
  cross-module `<see cref>` is written fully qualified instead, so no `using` exists for a comment.
  A module reaches another only through its public types; `Search/` never opens `control.duckdb`.
  What no concept owns and more than one module is handed — telemetry, the durable store, the key
  ring, authentication and the host and origin checks beside it, settings, the free space on a disk, the gate hold (`GateHold`) and the per-key gate (`KeyedGate`), the project record and its route binding, the outcome type every
  index-backed answer returns, the repository URL classifier, the tool arguments and the tool
  reply — lives in `Infrastructure/`, the one folder not named after a concept, and nothing else does: reading an index is a module and
  has one (ADR-0005, revisited for #153). Only `Program.cs` stays at the root. `ModuleBoundaryTests` turns the arrows into
  a failing build: it sweeps every ordered pair of module folders against an allow-list, so an arrow
  nobody wrote down fails by default and the allow-list and ADR-0005's prose change together. A
  module outside `Index/` and `Refresh/` reaches an index through `IndexReaders` and never names
  `ProjectIndexes`. `Reading/` is where `IndexReaders` lives, and it is the only folder outside
  `Index/` that may name the attach-and-lease type. The test project mirrors the folders.
- Endpoints are inline lambdas in `Program.cs`, grouped with `MapGroup`. Logic lives in a service;
  a handler that needs more than one statement of its own is a handler doing too much. Once
  `Program.cs` passes about 150 lines, an endpoint group moves to a `static void MapX(this
  RouteGroupBuilder)` extension in its module's folder, and the handlers stay one statement each.
- A handler under `/api/projects/{project}` maps onto `api.MapProject()` and declares a `Project`
  parameter, never a slug. Whether the project exists is `BoundProject`'s question, asked once per
  request and answered with one sentence; a handler that asks it again is a handler on the wrong group.
- Group related DTOs at the top of the file that uses them. One type per file is not a rule here.
- No interfaces for the sake of mocking. Tests use a real DuckDB.

## Testing

- **Integration-first, against a real DuckDB.** Nearly all the correctness in this system is SQL:
  BM25 scoping, `repo_id` filtering, the shadow swap. A mocked database proves the mock works.
- xunit.v3 with its built-in `Assert`; no assertion library. The host runs in-process through
  `WebApplicationFactory`, and a test that talks MCP uses the SDK's own client.
- Each test class gets its own temp directory and real database file, deleted on dispose. Never
  `:memory:` — attach, `USE`, shadow-and-swap and Parquet restore are all about files.
- **Pin the search engine in every search test, and cover both paths.** `INSTALL fts` fails offline
  and silently leaves `FtsAvailable = false`, so an unpinned suite tests full-text search on a
  laptop and a substring scan on CI, and the two rank results differently.
- **A new GET route under `/api` gets a request in `ApiContractTests`**, chosen so its answer is
  not empty, or a reason on that test's exclusion list; the test fails until it has one. Its snapshot
  is rewritten only on request, with `CODEEXPLORER_UPDATE_API_CONTRACT=1`, and the diff is reviewed
  like code.
- Cover the states a client can catch the server in, not just the happy path: project restoring,
  rebuild in progress, a swap mid-query.
- **No test hooks in committed code.** A seam added to production code only so a test can pause it
  or change what it does at an exact point — an internal `Func<Task>?` or `Action?` it calls
  mid-method, set through `InternalsVisibleTo` — may be added to reproduce a race or a failure while
  fixing it. It is removed again, together with every test that needs it, before the change is
  committed. Say in the pull request how the issue was reproduced and that the fix was checked
  against that reproduction; keep only the tests that reach the behaviour without the hook.

## Performance

- **A performance change is proven by a before/after run on a real index**, the kind in
  `CodeExplorer/data/indexes`. A green test shows the answer stayed the same; it does not show the
  read got cheaper.
- Measure with the query-plan switch, `CODEEXPLORER_EXPLAIN_DIR`. `Reading/QueryPlan.cs` says what
  it writes for each read and how a test turns it on. The numbers to compare are DuckDB's own, in
  the profile beside each statement: `query.total_time`, and `intermediate_rows` per operator.
  1. **Record the baseline first**, on a clean `HEAD`, before anything is edited. Start the server
     with the switch on and call the affected endpoint or tool about ten times per case. Keep the
     answers too.
  2. Make the change and repeat into a second directory, against the same index. A refresh in
     between makes the baseline stale: take it again.
  3. Report, per case, the median `total_time` before and after, the row count at the operator the
     change targets, and whether the answers are identical.
- A change already written with no baseline gets one by stashing only its source
  (`git stash push -- <file>`), then popping it.
- Plans taken on a customer index go in `docs/evaluation/`, which is gitignored.

## Errors

Two kinds of failure, two mechanisms. Never mix them.

- **Semantic failure returns a normal result**: a plain string saying what went wrong and what to
  try instead. No matches, an unknown project, a malformed pattern, an index still restoring — all
  of these are answers. Malformed input must never look like a real negative: an empty result is an
  answer the caller acts on, so an error that arrives shaped like one teaches the agent something
  false.
- **Infrastructure failure throws** `McpException`, with the remediation in the message.
- A refresh reports a failure through its status, whose reader cannot reach the server's disk. Only
  an `McpException` or an `ExplainedFailureException` reaches it in its own words, so a sentence
  written for that reader on the refresh path throws one of the two and names no server path; any
  other exception is reported as the project and the phase it failed in, and logged whole (#262).
- Distinguish "no results" from "results existed and filters excluded them". They read identically
  to an agent and mean opposite things.
- API errors return `new { error = "..." }` with the matching status code. No `ProblemDetails`, no
  Result type, no exception middleware.
- Every swallowed exception carries a comment saying why it is safe to swallow.

## Async and cancellation

- `CancellationToken` on every async path, threaded through to the DuckDB command. An agent that
  abandons a slow search must not leave a query burning one of two cores on a shared replica.
- No `.Result`, no `.Wait()`, no `GetAwaiter().GetResult()`.
- Background work is handed off explicitly — expose the `Task` so callers can await it, as
  `RefreshService.Pending` does. Never a bare fire-and-forget.

## Storage

- Every connection runs `USE <project slug>` before querying, every time it is checked out. Never
  rely on a binding a connection already has: `DETACH` succeeds regardless of who is using the
  database, and the next statement on that connection fails with `Binder Error: Catalog does not
  exist!`. Connections themselves are pooled per project (ADR-0003, revisited for #149) — what may
  not be reused is the binding, not the socket — and whatever detaches a project's catalog empties
  that project's pool, because a pooled connection bound to a catalog that is gone is that same
  error handed to whoever borrows it next.
- Qualify nothing against `fts_main_lines`. `match_bm25` resolves its internal tables unqualified,
  so it works only against the current database (duckdb/duckdb#13523).
- No transaction writes to two projects. DuckDB forbids it and nothing here needs it.
- A refresh builds a shadow index and swaps. Never mutate a live index in place.
- Projects, repositories and credentials live in `control.duckdb`, never in a project index. The
  control database is not shadow-rebuilt and not exported to Parquet; it is backed up as a file.
- Annotate non-obvious SQL inline — why a join is skipped, why a value is safe to inline, what a
  CTE holds.

## Git

- LibGit2Sharp, never the git CLI. Credentials go through `CredentialsProvider` so a token never
  reaches process arguments or a URL on disk.
- A stored credential is `IDataProtector` ciphertext in the control database. It is write-only in
  the UI and the API (readable only as set or not set), and it never appears in a log, a span or an
  error message.
- Clones are bare and carry full history (ADR-0007; they were shallow until it). Read the file list
  from the HEAD tree and content from blobs; there is no working copy to walk, and therefore no
  `.gitignore` handling. A clone is kept between refreshes and is the largest thing on the ephemeral
  disk, so anything that adds to what a refresh transfers is sized by the free-space gate first.
- Refuse a repository that declares `filter=lfs`. libgit2 has no LFS support and would index
  pointer files as though they were source — a silent wrong answer, not an error.

## Telemetry

- One static `Telemetry` class holds every instrument. One `ServiceName` constant names the
  `ActivitySource`, the `Meter`, and their registrations.
- Metric and tag names are dotted and prefixed `codeexplorer.`.
- **Every span and metric carries the project slug.** With several projects on one replica,
  untagged telemetry cannot answer which department is slow.
- Recording goes through one chokepoint per operation, so a new entry point cannot report a
  different set of attributes than the existing ones.

## Comments

- Comment the decision, not the mechanics. `// open the connection` is noise; why this connection is
  opened here rather than reused is not.
- When code exists because something else did not work, say what did not work.
- Document every `const` whose value is a judgement call, with the judgement.
- `[Description]` text on MCP tools is agent-facing prose and is part of the product. Write it as
  carefully as the code. Tool names match the shell verbs a model already knows — `grep`, `glob`,
  `list_tree` — so the prior transfers.

## TypeScript

- `strict` is on. (The proof of concept ran without it while writing code that would have passed
  anyway; there is no reason to inherit the gap.)
- Named function declarations for components, not arrow consts. One component per file, PascalCase
  filename matching the export.
- **The web app mirrors the server's module folders** (ADR-0005): `web/src/features/<concept>/`
  holds that concept's components, its query definitions, and in `api.ts` the calls it makes and the
  shapes they answer with, `web/src/routes/` the file-based routes, `web/src/components/` only what
  every feature uses, `web/src/lib/` the HTTP client and its hooks in `http.ts`, the auth read the
  frame and that client both need, the shared query-key roots and the URL contracts in `lib/urls/`,
  and `web/src/hooks/` what more than one feature reuses. A feature folder is a boundary, not a
  bucket.
- **A response shape is declared by the feature that reads it**, never in `lib/`: the shapes are
  hand-mirrored from the C# records with no OpenAPI document to generate them from, and the feature
  that would see a mismatch is the one that should hold the declaration. `ApiContractTests` pins the
  JSON property names of every GET answer under `/api` in `CodeExplorer.Tests/ApiContract.txt`, so
  a property renamed, removed or added in one of those answers fails the server's suite; a pull
  request that changes that snapshot changes the web type mirroring the route in the same pull
  request. The answers to POST, PUT and DELETE, and the error body, are not in it.
  A shape two features read is imported from the feature that owns the concept — `CommitRef` from
  `features/history` — and a shared component under `components/`, which may not reach into a
  feature at all, declares the fields it renders as its own prop type. The one exception is the auth
  read in `lib/auth.ts`: it is the session the frame is drawn inside rather than any concept's
  answer, and it sits beside the client with the 401 hook and the sign-in URL, which are the rest of
  the same decision about who may call `/api`. Neither `components/` nor `lib/`
  may import from `features/`, and a lint rule fails `vp check` on one that does, as
  `ModuleBoundaryTests` does for the server. `web/src/app/` is the frame — the sidebar, the top bar,
  the root layout and the navigation table — and is the one shared folder that may depend on
  features, since naming every view is what it is for.
- Shareable state lives in the URL as TanStack Router search params, typed with `validateSearch`,
  so a view can be linked. No state library. TanStack Query is the read cache and not an exception
  to that: nothing a link should carry may live only in it.
- A route loader primes a query with `ensureQueryData` and the component reads it with
  `useSuspenseQuery`. Writes are `useMutation` and invalidate a key built from `lib/queryKeys.ts`,
  never a key spelled out at the call site.
- Tailwind utility classes and shadcn components, in their Base UI flavour (ADR-0004): compose with
  `render={<Link … />}`, not Radix's `asChild`. A shadcn component, once copied into
  `src/components/ui`, is project source: edit it there and never regenerate over it. No global
  stylesheet beyond Tailwind's entry file, the theme tokens, and the `th-*` palette the highlighter
  needs — `@tanstack/highlight` emits class names onto spans this code never sees, so its colours
  cannot be utility classes and belong with the other tokens. Inline styles only for computed values.
- Syntax highlighting is `@tanstack/highlight` with the C# and X# definitions kept in this repo,
  sharing the pattern collector in `highlight/patterns.ts`. A language the library lacks gets a
  definition here, not a second highlighter, and gets tests: a bad pattern mis-colours a file
  instead of throwing, so pattern order is asserted rather than eyeballed.
- `vp check` and `vp test` are the gate (ADR-0004). `vp check` type-checks as well as formatting and
  linting (`lint.options.typeCheck`), so no separate `tsc -b` is needed. Lint rules are configured in
  `vite.config.ts`; a rule switched off carries the decision it conflicts with, never "it was noisy".
- React Compiler is on, so memoisation is its job: no hand-written `useMemo` or `useCallback`. One
  kept anyway carries a comment naming the measurement that justified it — the profile that showed
  the compiler missing it, not an assumption that a render was slow. The exception is a value a
  lint rule demands be stable, such as a context `value` in `components/ui`, where the rule and not
  the compiler decides.
