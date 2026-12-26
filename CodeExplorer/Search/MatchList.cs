using System.Globalization;
using CodeExplorer.Infrastructure;
using CodeExplorer.Language;
using CodeExplorer.Reading;
using DuckDB.NET.Data;

namespace CodeExplorer.Search;

/// <summary>Everything a list_matches call asks for. Bounds are enforced by <see cref="MatchList" />.</summary>
/// <param name="Query">An RE2 pattern. Always a pattern: there is nothing to deduplicate about a literal.</param>
/// <param name="Filter">Which files to search, the shape every index search takes (<see cref="FileFilter" />).</param>
/// <param name="Group">Which capture group to collect, or 0 for the whole match.</param>
/// <param name="CaseSensitive">Whether the pattern matches case exactly.</param>
/// <param name="WholeWord">Anchors the pattern on word boundaries.</param>
/// <param name="Limit">How many distinct values to return, most frequent first.</param>
public sealed record MatchListRequest(
    string Query,
    FileFilter Filter,
    int Group = 0,
    bool CaseSensitive = false,
    bool WholeWord = false,
    int Limit = MatchList.DefaultLimit);

/// <summary>
///     One distinct value: how many times it was matched, and in how many files. The two differ
///     whenever a value repeats within a file, which is what tells a constant used everywhere from one
///     used twenty times in one place.
/// </summary>
public sealed record DistinctMatch(string Value, long Count, int Files);

/// <summary>
///     The distinct values, most frequent first; the answer when the listing was not a
///     <see cref="Problem" />. <see cref="TotalDistinct" /> counts every value and
///     <see cref="Matches" /> the first <c>limit</c> of them, so a caller can say what it is not
///     showing. <see cref="FilesMatchingWithoutFilters" /> is filled only when nothing matched under
///     filters: "this pattern matches nothing" and "your filters hid every value" read identically
///     and mean opposite things. Files, not lines, so the three searches say a filtered miss in one unit.
/// </summary>
public sealed record MatchListResult(
    int TotalDistinct,
    long TotalMatches,
    int TotalFiles,
    IReadOnlyList<DistinctMatch> Matches,
    int? FilesMatchingWithoutFilters) : Outcome;

/// <summary>
///     The distinct values a pattern matches across a project — the indexed equivalent of
///     <c>grep -o … | sort | uniq -c</c>, and the tool for "what values exist?" rather than "where is
///     this?". Extraction is <c>regexp_extract_all</c> with the capture-group index and the
///     deduplication is a <c>GROUP BY</c>, so the whole answer is computed in DuckDB (ADR-0004) and
///     only the distinct values cross the wire. Nothing here opens <c>control.duckdb</c> (ADR-0005).
/// </summary>
public sealed class MatchList(IndexReaders readers, IConfiguration configuration)
{
    /// <summary>How long a listing may run before it is stopped and refused (<see cref="SearchTimeout" />).</summary>
    private readonly int _timeoutSeconds = SearchTimeout.Seconds(configuration);

    /// <summary>Named on the search telemetry, so a dashboard can tell this apart from a grep.</summary>
    public const string Engine = "match list";

    /// <summary>
    ///     Two hundred values is a vocabulary an agent can read; past it the answer is a data dump and
    ///     the right next move is a narrower pattern, which the reply says.
    /// </summary>
    public const int DefaultLimit = 200;

    /// <summary>
    ///     A thousand short values is roughly the reply cap, so a higher ceiling would only be
    ///     truncated; narrowing the pattern is the honest way to see more.
    /// </summary>
    public const int MaxLimit = 1000;

    /// <summary>
    ///     RE2 numbers groups from 1 and stops well before this; the ceiling exists so the value can be
    ///     inlined into the SQL as the literal <c>regexp_extract_all</c> requires.
    /// </summary>
    public const int MaxGroup = 9;

    /// <summary>
    ///     Every match listing goes through here, which is what makes this the one place such a search
    ///     is recorded. It is the only public method for the same reason grep has one: a second entry
    ///     point has nothing else to call.
    /// </summary>
    public Task<Outcome> ListAsync(string slug, MatchListRequest request,
        CancellationToken cancellationToken) =>
        Telemetry.Search(slug, Engine, () => RunAsync(slug, request, cancellationToken),
            (MatchListResult result) => new Telemetry.Measured(result.TotalFiles, result.TotalMatches));

    private async Task<Outcome> RunAsync(string slug, MatchListRequest request,
        CancellationToken cancellationToken)
    {
        if (PatternQuery.Refusal(request.Query, request.Filter, true,
                "The pattern is empty. Pass an RE2 pattern with parentheses around the part you want, "
                + "such as \"PackageReference Include=\\\"([^\\\"]+)\\\"\" with group=1.", out string query)
            is { } refused)
            return refused;

        if (request.Group is < 0 or > MaxGroup)
            return new Problem(
                $"group={request.Group} is out of range; it must be 0 for the whole match or 1-{MaxGroup} for a capture group.");

        // Checked before the engine sees the group rather than left to it: DuckDB reports a missing group
        // as an invalid argument, which reads as a broken pattern and sends the caller off fixing a
        // parenthesis that was never wrong. A pattern that does not compile has no groups to count, so
        // it is compiled alone before the count refuses, and before a whole-word wrapping balances it.
        // The count answers without running the search, so it also comes after a compile of each
        // wrapped form the search would have run: one can be too large for RE2 where the bare pattern
        // fits, and that refusal is the one to fix first (#372).
        int groups = Re2.CaptureGroups(query);
        Problem? missingGroup = request.Group > groups
            ? new Problem(
                $"The pattern has {(groups == 0 ? "no capture groups" : $"only {groups} capture {ToolReply.Plural(groups, "group")}")}, so group={request.Group} cannot be extracted. "
                + "Put parentheses around the part that varies, or use group=0 for the whole match.")
            : null;
        string[] compileAlone = missingGroup is null
            ? request.WholeWord ? [query] : []
            : [query, .. request.WholeWord ? WholeWordPatterns(query) : []];
        return await PatternQuery.TimedAsync(_timeoutSeconds,
            limited => request.Filter.OverIndexAsync(readers, slug, (index, filter, _) =>
            {
                var token = limited(index.Connection);
                return PatternQuery.GuardedAsync(index.Connection, compileAlone,
                    PatternQuery.LineFlags(request.CaseSensitive),
                    () => missingGroup is not null
                        ? Task.FromResult<Outcome>(missingGroup)
                        : QueryAsync(index, request, filter, query, token), token);
            }, cancellationToken),
            cancellationToken);
    }

    private static async Task<Outcome> QueryAsync(IndexReader index, MatchListRequest request, FileFilter filter,
        string query, CancellationToken cancellationToken)
    {
        var connection = index.Connection;
        int limit = Math.Clamp(request.Limit, 1, MaxLimit);

        // A whole word is tested with one form and extracted from another (SymbolText.WholeWordMatches),
        // whose group 2 is the caller's whole match and so whose group n + 2 is the caller's group n. The
        // rest of a line after its last whole word comes back as an empty value, so empty values are
        // dropped before unnest rather than after, where each would have been a row.
        var lineParameters = PatternQuery.LineParameters(query, request.WholeWord, request.CaseSensitive);
        List<DuckDBParameter> matchParameters =
            [.. lineParameters, new("extract", ExtractPattern(query, request.WholeWord))];
        int group = request.WholeWord ? request.Group + 2 : request.Group;
        var fileParameters = new List<DuckDBParameter>();
        string fileFilter = filter.Sql(fileParameters);

        var matches = new List<DistinctMatch>();
        int totalDistinct = 0;
        long totalMatches = 0;
        int totalFiles = 0;

        // regexp_matches narrows to the lines that match before regexp_extract_all runs over them,
        // which is the difference between extracting from a project and extracting from its hits.
        // unnest flattens the per-line array, so a line matching three times contributes three
        // rows, the way `grep -o` emits one line per match. The group index is inlined because
        // regexp_extract_all takes it as a literal; it is bounded above, so it is a small integer,
        // and it is spelled in the invariant culture because a literal is SQL text, not display text.
        string groupLiteral = group.ToString(CultureInfo.InvariantCulture);
        await using (var command = connection.Query($"""
                                                     WITH extracted AS (
                                                         SELECT l.file_id,
                                                                unnest(list_filter(regexp_extract_all(l.content, $extract, {groupLiteral}, $flags), lambda v: v <> '')) AS value
                                                         FROM lines l JOIN files f USING (file_id)
                                                         WHERE {PatternQuery.LineMatch}{fileFilter}),
                                                     grouped AS (
                                                         SELECT value, count(*) AS n, count(DISTINCT file_id) AS files
                                                         FROM extracted WHERE value <> '' GROUP BY value),
                                                     totals AS (
                                                         SELECT count(*) AS total_distinct, coalesce(sum(n), 0) AS total_matches,
                                                                -- The same WHERE the grouping uses: a file whose capture
                                                                -- group came back empty every time contributed no value
                                                                -- and must not be counted as a file one came from.
                                                                (SELECT count(DISTINCT file_id) FROM extracted WHERE value <> '') AS total_files
                                                         FROM grouped)
                                                     SELECT g.value, g.n, g.files, t.total_distinct, t.total_matches, t.total_files
                                                     FROM grouped g CROSS JOIN totals t
                                                     ORDER BY g.n DESC, g.value
                                                     LIMIT $limit
                                                     """, [.. matchParameters, .. fileParameters, new("limit", limit)]))
        await using (var reader = await command.ReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                matches.Add(new DistinctMatch(reader.Text("value"), reader.Int64("n"),
                    (int)reader.Int64("files")));
                totalDistinct = (int)reader.Int64("total_distinct");
                totalMatches = reader.Int64("total_matches");
                totalFiles = (int)reader.Int64("total_files");
            }
        }

        int? withoutFilters = null;
        if (totalDistinct == 0 && filter.Any)
            // Same pattern, no file filters: a second pass only on the empty answer, so the common
            // case pays nothing.
            withoutFilters = await PatternQuery.FilesMatchingAsync(connection, PatternQuery.LineMatch,
                lineParameters, cancellationToken);

        return new MatchListResult(totalDistinct, totalMatches, totalFiles, matches, withoutFilters);
    }

    /// <summary>
    ///     The pattern the values are extracted with: the caller's, or for whole words the form whose
    ///     group 2 is the caller's whole match (<see cref="SymbolText.WholeWordMatches" />). The one
    ///     spelling, so the compile alone before a missing group is named checks what the search runs.
    /// </summary>
    private static string ExtractPattern(string query, bool wholeWord) =>
        wholeWord ? SymbolText.WholeWordMatches(query) : query;

    /// <summary>
    ///     Every pattern <see cref="QueryAsync" /> binds for a whole-word listing: the line test
    ///     (<see cref="PatternQuery.LineParameters" />) and the extract. Kept beside the extract, so a
    ///     form added to the search is added to the compile that stands in for it when a missing group
    ///     keeps the search from running (#372). Both are compiled, rather than the larger one alone,
    ///     because which is larger is RE2's accounting and not something to rely on here.
    /// </summary>
    private static string[] WholeWordPatterns(string query) =>
        [PatternQuery.LinePattern(query, true), ExtractPattern(query, true)];
}
