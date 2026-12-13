using System.Data;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using FirebirdSql.Data.FirebirdClient;

namespace Fbtab;

public enum ExportStatus
{
    Ok,

    /// <summary>The script or one of its statements failed; other files can still run.</summary>
    Failed,

    /// <summary>No connection or wrong credentials: nothing else will work either.</summary>
    ConnectionFailed,

    Cancelled,
}

/// <summary>What happened to one sql file.</summary>
/// <param name="Name">File name without extension.</param>
/// <param name="Rows">Rows written, all result sets of the file together.</param>
/// <param name="Files">Finished tsv files, full paths.</param>
public sealed record ExportOutcome(
    string Name,
    ExportStatus Status,
    long Rows,
    double Seconds,
    IReadOnlyList<string> Files,
    string? SqlState = null,
    string? Message = null);

public sealed record ColumnInfo(string Name, string Type, int? Length, int? Scale, bool? Nullable);

/// <summary>Runs sql files, each on its own connection in its own read-only transaction, and writes tsv.</summary>
/// <param name="allowDml">Run INSERT, UPDATE, DELETE and MERGE too. The transaction stays read only, so the server
/// lets them change global temporary tables only: a list loaded into one can then be joined in a query.</param>
/// <param name="prepareOnly">Prepare the statements and write their plans, run nothing. All files then share one
/// connection (opening one can take seconds over a slow link); dispose the exporter to close it.</param>
public sealed partial class Exporter(
    ConnectionSettings settings,
    string outDir,
    Isolation defaultIsolation = Isolation.ReadCommitted,
    bool allowDml = false,
    bool prepareOnly = false) : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    // Rows asked from the server at once by the driver's own protocol (its default is 200). Over a slow link
    // every request costs a round trip; the server still cuts a batch to what fits its buffer.
    private const int FetchRows = 2000;

    private const int MaxNativeStatementBytes = 65535;

    private bool _compressionWarned;

    // With prepareOnly: the connection kept from one file to the next.
    private FbConnection? _kept;

    /// <summary>Called from the reading thread about once a second: file name and rows written so far.</summary>
    public Action<string, long>? Progress { get; set; }

    /// <summary>Something the user should know that is not an error.</summary>
    public Action<string>? Warning { get; set; }

    public ExportOutcome ExportFile(string sqlPath, CancellationToken cancel = default)
    {
        var name = Path.GetFileNameWithoutExtension(sqlPath);
        var watch = Stopwatch.StartNew();
        var files = new List<string>();
        long rows = 0;

        // A damaged answer of the server can reach the driver as an error with no text at all; a failure
        // without a word of explanation is of no use in a log.
        ExportOutcome Result(ExportStatus status, string? sqlState = null, string? message = null) =>
            new(name, status, rows, watch.Elapsed.TotalSeconds, files, sqlState,
                status != ExportStatus.Ok && string.IsNullOrWhiteSpace(message)
                    ? "the driver gave no error text: the connection broke or the answer of the server was damaged"
                    : OneLine(message));

        SqlScript script;
        try
        {
            script = SqlScriptParser.Parse(File.ReadAllText(sqlPath, Encoding.UTF8));
        }
        catch (IOException e)
        {
            return Result(ExportStatus.Failed, message: e.Message);
        }

        var forbidden = script.Statements.FirstOrDefault(s => s.Kind == StatementKind.Forbidden || (s.Kind == StatementKind.Dml && !allowDml));
        if (forbidden is not null)
        {
            return Result(ExportStatus.Failed, message: forbidden.Kind == StatementKind.Dml
                ? $"line {forbidden.Line}: INSERT, UPDATE, DELETE and MERGE run only with --allow-dml, found: {Head(forbidden.Text)}"
                : $"line {forbidden.Line}: only SELECT, WITH, EXECUTE BLOCK and EXECUTE PROCEDURE are allowed"
                  + (allowDml ? " (and INSERT, UPDATE, DELETE, MERGE)" : "") + $", found: {Head(forbidden.Text)}");
        }

        // Statements run in their order; queries are described before anything runs, DML is not.
        var statements = script.Statements.Where(s => s.Kind is StatementKind.Query or StatementKind.Dml).ToList();
        if (statements.Count == 0)
        {
            return Result(ExportStatus.Failed, message: "no query in the file");
        }

        // The driver passes the length of the text to fbclient as 16 bits: a longer statement would reach
        // the server cut ("Unexpected end of command"), so it is refused here in plain words.
        if (settings.Native && statements.FirstOrDefault(s => Encoding.UTF8.GetByteCount(s.Text) > MaxNativeStatementBytes) is { } tooLong)
        {
            return Result(ExportStatus.Failed, message:
                $"line {tooLong.Line}: the statement is {Encoding.UTF8.GetByteCount(tooLong.Text)} bytes, and through fbclient at most {MaxNativeStatementBytes} can be sent; shorten it (comments count) or connect with --managed");
        }

        Directory.CreateDirectory(outDir);
        var isolation = script.Isolation ?? defaultIsolation;

        FbConnection connection;
        try
        {
            connection = _kept ?? Connector.Open(settings);
        }
        catch (FbException e)
        {
            return Result(ExportStatus.ConnectionFailed, e.SQLSTATE, e.Message);
        }
        catch (Exception e) when (!IsFatal(e))
        {
            return Result(ExportStatus.ConnectionFailed, message: Unexpected(e));
        }

        var planPath = Path.Combine(outDir, name + ".plan.txt");
        var run = new RunLog();
        try
        {
            File.Delete(planPath);
            var outcome = Run(connection, statements, isolation, name, planPath, run, files, r => rows = r, Result, cancel);
            if (run.PlanWritten && !prepareOnly && outcome.Status != ExportStatus.ConnectionFailed)
            {
                AppendRun(connection, planPath, run, outcome);
            }

            // A statement that failed to prepare leaves the connection as it was; a lost one is not kept.
            if (prepareOnly && outcome.Status != ExportStatus.ConnectionFailed)
            {
                _kept = connection;
            }

            return outcome;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Result(ExportStatus.Failed, message: e.Message);
        }
        finally
        {
            if (!ReferenceEquals(connection, _kept))
            {
                Close(connection);
            }
        }
    }

    public void Dispose()
    {
        if (_kept is not null)
        {
            Close(_kept);
            _kept = null;
        }
    }

    private static void Close(FbConnection connection)
    {
        try
        {
            connection.Dispose();
        }
        catch (Exception e) when (!IsFatal(e))
        {
            // A connection left in a bad state may fail to close; the outcome is already decided.
        }
    }

    private ExportOutcome Run(
        FbConnection connection,
        List<SqlStatement> statements,
        Isolation isolation,
        string name,
        string planPath,
        RunLog run,
        List<string> files,
        Action<long> setRows,
        Func<ExportStatus, string?, string?, ExportOutcome> result,
        CancellationToken cancel)
    {
        long rows = 0;
        FbCommand? running = null;
        using var registration = cancel.Register(() =>
        {
            try
            {
                running?.Cancel();
            }
            catch (Exception)
            {
                // The statement may have just finished; the loop sees the token anyway.
            }
        });

        try
        {
            // Every statement is prepared before the first one runs, so a mistake in the last query of a
            // file shows up at once and not after an hour of the first, and the plans are on disk before
            // anything can hang. The exception is INSERT ... VALUES: a list loaded into a temporary table
            // can be thousands of them, each prepare is a round trip to the server, and they have no plan.
            var prepared = new List<Prepared?>();
            using (var describing = connection.BeginTransaction(TransactionOptions(isolation)))
            {
                foreach (var statement in statements)
                {
                    if (IsPlainInsert(statement))
                    {
                        prepared.Add(null);
                        continue;
                    }

                    try
                    {
                        prepared.Add(Prepare(connection, describing, statement, settings.Native));
                    }
                    catch (FbException e)
                    {
                        return result(
                            IsConnectionLost(e) ? ExportStatus.ConnectionFailed : ExportStatus.Failed,
                            e.SQLSTATE,
                            $"line {statement.Line}: {e.Message}");
                    }
                }

                describing.Rollback();
            }

            // Files are numbered by the statements that return rows: <name>.tsv, <name>_2.tsv, ...
            var outputs = 0;
            for (var i = 0; i < statements.Count; i++)
            {
                var columns = statements[i].Kind == StatementKind.Query ? prepared[i]?.Columns : null;
                run.Statements.Add(new StatementRun(
                    i + 1,
                    statements[i],
                    prepared[i],
                    columns is { Count: > 0 } ? (++outputs == 1 ? name : $"{name}_{outputs}") : null));
            }

            WritePlans(planPath, name, run);
            run.PlanWritten = true;
            if (prepareOnly)
            {
                return result(ExportStatus.Ok, null, null);
            }

            WideTypesAsText(connection);
            using var transaction = connection.BeginTransaction(TransactionOptions(isolation));
            var server = ReadServerInfo(connection, transaction);
            if (settings.Compress && server.Compressed == false && !_compressionWarned)
            {
                _compressionWarned = true;
                Warning?.Invoke(settings.Native
                    ? "the connection is not compressed: through fbclient compression is switched on by the line \"WireCompression = true\" in the firebird.conf next to fbclient"
                    : "the connection is not compressed: the server did not agree to it");
            }

            foreach (var item in run.Statements)
            {
                cancel.ThrowIfCancellationRequested();
                var statement = item.Statement;
                using var command = new FbCommand(statement.Text, connection, transaction) { FetchSize = FetchRows };
                running = command;
                item.State = "running";
                var watch = Stopwatch.StartNew();
                try
                {
                    if (item.BaseName is null)
                    {
                        command.ExecuteNonQuery();
                        item.ExecuteSeconds = watch.Elapsed.TotalSeconds;
                        item.State = "done";
                        continue;
                    }

                    var before = rows;
                    var written = ExportQuery(
                        command, item, item.Prepared!.Columns!, isolation, server, cancel, r => Progress?.Invoke(name, before + r));
                    item.State = "done";
                    if (written is { } w)
                    {
                        rows += w.Rows;
                        setRows(rows);
                        files.Add(w.Path);
                    }
                }
                catch (FbException e) when (!cancel.IsCancellationRequested)
                {
                    item.State = "failed";
                    item.TotalSeconds = watch.Elapsed.TotalSeconds;
                    return result(
                        IsConnectionLost(e) ? ExportStatus.ConnectionFailed : ExportStatus.Failed,
                        e.SQLSTATE,
                        $"line {statement.Line}: {e.Message}");
                }
                catch (Exception) when (item.State == "running")
                {
                    item.State = cancel.IsCancellationRequested ? "cancelled" : "failed";
                    item.TotalSeconds = watch.Elapsed.TotalSeconds;
                    throw;
                }
                finally
                {
                    running = null;
                }
            }

            transaction.Rollback();
            return result(ExportStatus.Ok, null, null);
        }
        catch (Exception e) when (cancel.IsCancellationRequested && !IsFatal(e))
        {
            return result(ExportStatus.Cancelled, null, "cancelled");
        }
        catch (FbException e)
        {
            return result(IsConnectionLost(e) ? ExportStatus.ConnectionFailed : ExportStatus.Failed, e.SQLSTATE, e.Message);
        }
        catch (ValueException e)
        {
            // The file stays as .part; the run goes on.
            return result(ExportStatus.Failed, null, e.Message);
        }
        catch (Exception e) when (!IsFatal(e))
        {
            // Anything else the driver or the disk throws, a damaged answer from the server included: it
            // fails this file, not the run.
            return result(ExportStatus.Failed, null, Unexpected(e));
        }
    }

    private static bool IsFatal(Exception e) => e is OutOfMemoryException or AccessViolationException;

    private static string Unexpected(Exception e) => $"{e.GetType().Name}: {e.Message}";

    private sealed class ValueException(string message, Exception inner) : Exception(message, inner);

    private (string Path, long Rows)? ExportQuery(
        FbCommand command,
        StatementRun item,
        IReadOnlyList<ColumnInfo> columns,
        Isolation isolation,
        ServerInfo server,
        CancellationToken cancel,
        Action<long> progress)
    {
        var baseName = item.BaseName!;
        var statement = item.Statement;
        var tsvPath = Path.Combine(outDir, baseName + ".tsv");
        var partPath = tsvPath + ".part";
        var metaPath = Path.Combine(outDir, baseName + ".meta.json");
        File.Delete(tsvPath);
        File.Delete(metaPath);

        var started = DateTime.UtcNow;
        var watch = Stopwatch.StartNew();
        long rows = 0;
        command.Prepare();
        if (settings.Native)
        {
            NativeNames.Shorten(command);
        }

        using (var reader = command.ExecuteReader(CommandBehavior.SequentialAccess))
        {
            // The cursor is open. Firebird does most of the work, a sort included, when the first row is asked for,
            // so "execute" is usually short and the time of the query itself is in "fetch".
            item.ExecuteSeconds = watch.Elapsed.TotalSeconds;
            if (reader.FieldCount == 0)
            {
                return null;
            }

            if (reader.FieldCount != columns.Count)
            {
                throw new InvalidOperationException("The query returned other columns than it was described with.");
            }

            var types = columns.Select(c => c.Type).ToArray();
            var scales = columns.Select(c => c.Scale).ToArray();

            // Through fbclient the driver reads a value of a zero-length type ('' as a literal is CHAR(0)) as NULL.
            // Where the column cannot be NULL it is the empty string; a nullable CHAR(0) expression stays ambiguous.
            var alwaysEmpty = columns.Select(c => c is { Type: "CHAR" or "VARCHAR", Length: 0, Nullable: false }).ToArray();

            using var stream = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16);
            using var text = new StreamWriter(stream, Utf8NoBom, 1 << 16);
            var tsv = new TsvWriter(text);
            foreach (var column in columns)
            {
                tsv.Field(column.Name);
            }

            tsv.EndRow();

            var nextReport = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
            while (reader.Read())
            {
                var i = 0;
                try
                {
                    for (; i < types.Length; i++)
                    {
                        var value = reader.GetValue(i);
                        tsv.Field(value is DBNull && alwaysEmpty[i] ? "" : ValueFormatter.Format(value, types[i], scales[i]));
                    }
                }
                catch (Exception e) when (e is OverflowException or ArgumentException or InvalidCastException or FormatException or InvalidOperationException)
                {
                    // The driver could not turn a value into a .NET one.
                    throw new ValueException($"cannot read a value of column {columns[i].Name}: {e.Message}", e);
                }

                tsv.EndRow();
                rows++;
                item.Rows = rows;
                if ((rows & 0xFF) == 0)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (Stopwatch.GetTimestamp() >= nextReport)
                    {
                        progress(rows);
                        nextReport = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
                    }
                }
            }
        }

        cancel.ThrowIfCancellationRequested();
        item.TotalSeconds = watch.Elapsed.TotalSeconds;
        File.Move(partPath, tsvPath, overwrite: true);
        WriteMeta(metaPath, baseName, statement, columns, rows, started, DateTime.UtcNow, isolation, server, item);
        return (tsvPath, rows);
    }

    // The columns as the server describes them and the plans it chose, without running the statement.
    private static Prepared Prepare(FbConnection connection, FbTransaction transaction, SqlStatement statement, bool native)
    {
        var watch = Stopwatch.StartNew();
        using var command = new FbCommand(statement.Text, connection, transaction);
        using var reader = command.ExecuteReader(CommandBehavior.SchemaOnly);
        var seconds = watch.Elapsed.TotalSeconds;
        var plan = Plan(command.GetCommandPlan);
        var explained = Plan(command.GetCommandExplainedPlan);
        if (statement.Kind != StatementKind.Query)
        {
            return new Prepared(null, plan, explained, seconds);
        }

        DataTable? schema = null;
        try
        {
            schema = reader.GetSchemaTable();
        }
        catch (FbException)
        {
            // Names and types are enough to write the file; length, scale and nullability are extras.
        }

        // Through fbclient the driver has the names cut to 31 bytes; the statement gives them whole.
        var names = native ? NativeNames.ReadFull(command) : null;
        if (names?.Count != reader.FieldCount)
        {
            names = null;
        }

        var columns = new List<ColumnInfo>(reader.FieldCount);
        for (var i = 0; i < reader.FieldCount; i++)
        {
            var type = reader.GetDataTypeName(i);
            if (type == "BLOB SUB_TYPE 1")
            {
                type = "BLOB SUB_TYPE TEXT";
            }

            int? length = null;
            int? scale = null;
            bool? nullable = null;
            if (schema is not null && i < schema.Rows.Count)
            {
                var row = schema.Rows[i];
                if (type is "CHAR" or "VARCHAR" && row["ColumnSize"] is int size)
                {
                    length = size;
                }

                if (type is "NUMERIC" or "DECIMAL" && row["NumericScale"] is not DBNull)
                {
                    scale = Convert.ToInt32(row["NumericScale"]);
                }

                if (row["AllowDBNull"] is bool allow)
                {
                    nullable = allow;
                }
            }

            columns.Add(new ColumnInfo(names?[i] ?? reader.GetName(i), type, length, scale, nullable));
        }

        return new Prepared(columns, plan, explained, seconds);
    }

    // An older server has no detailed plan, and a statement may have none at all.
    private static string? Plan(Func<string?> ask)
    {
        try
        {
            var plan = ask()?.Trim('\r', '\n', ' ');
            return string.IsNullOrEmpty(plan) ? null : plan;
        }
        catch (Exception e) when (e is FbException or InvalidOperationException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    // INSERT ... VALUES: nothing to plan, and there can be thousands of them.
    private static bool IsPlainInsert(SqlStatement statement) =>
        statement.Kind == StatementKind.Dml
        && statement.Text.TrimStart().StartsWith("insert", StringComparison.OrdinalIgnoreCase)
        && !SelectWord().IsMatch(statement.Text);

    [System.Text.RegularExpressions.GeneratedRegex(@"\b(select|with)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex SelectWord();

    private sealed record Prepared(IReadOnlyList<ColumnInfo>? Columns, string? Plan, string? Explained, double Seconds);

    /// <summary>One statement of the file while it runs: what the plan file says about it afterwards.</summary>
    private sealed class StatementRun(int number, SqlStatement statement, Prepared? prepared, string? baseName)
    {
        public int Number => number;

        public SqlStatement Statement => statement;

        public Prepared? Prepared => prepared;

        /// <summary>Name of the tsv without the extension; null for a statement that returns no rows.</summary>
        public string? BaseName => baseName;

        public string State { get; set; } = "not started";

        public long Rows { get; set; }

        public double? ExecuteSeconds { get; set; }

        public double? TotalSeconds { get; set; }
    }

    private sealed class RunLog
    {
        public List<StatementRun> Statements { get; } = [];

        public bool PlanWritten { get; set; }
    }

    private const string PlanRule = "----------------------------------------------------------------------";

    // Written before anything runs: a query that hangs or is cancelled has its plan on disk already.
    private static void WritePlans(string path, string name, RunLog run)
    {
        var text = new StringBuilder();
        text.Append("fbtab ").Append(AppVersion.Value).Append("  ").Append(name).Append(".sql\n");
        text.Append("Plans as the server prepared them, before anything ran.\n");
        foreach (var item in run.Statements)
        {
            text.Append(PlanRule).Append('\n');
            text.Append("statement ").Append(item.Number).Append(", line ").Append(item.Statement.Line);
            text.Append(item.BaseName is null ? ", no rows" : $" -> {item.BaseName}.tsv");
            text.Append("\n  ").Append(Head(item.Statement.Text)).Append("\n\n");
            if (item.Prepared is null)
            {
                text.Append("(INSERT ... VALUES: not prepared in advance)\n");
                continue;
            }

            text.Append(Normalize(item.Prepared.Plan) ?? "(no plan)").Append('\n');
            if (Normalize(item.Prepared.Explained) is { } explained)
            {
                text.Append('\n').Append(explained).Append('\n');
            }
        }

        File.WriteAllText(path, text.ToString(), Utf8NoBom);
    }

    private static string? Normalize(string? plan) => plan?.Replace("\r\n", "\n").Replace('\r', '\n');

    private const string IoSql = """
        select io.mon$page_reads, io.mon$page_writes, io.mon$page_fetches, io.mon$page_marks
        from mon$attachments a
        join mon$io_stats io on io.mon$stat_id = a.mon$stat_id
        where a.mon$attachment_id = current_connection
        """;

    private const string TablesSql = """
        select trim(t.mon$table_name), r.mon$record_seq_reads, r.mon$record_idx_reads,
          r.mon$record_inserts, r.mon$record_updates, r.mon$record_deletes
        from mon$attachments a
        join mon$table_stats t on t.mon$stat_id = a.mon$stat_id
        join mon$record_stats r on r.mon$stat_id = t.mon$record_stat_id
        where a.mon$attachment_id = current_connection
          and r.mon$record_seq_reads + r.mon$record_idx_reads + r.mon$record_inserts
            + r.mon$record_updates + r.mon$record_deletes > 0
        order by r.mon$record_seq_reads + r.mon$record_idx_reads desc, 1
        """;

    // After the run, cancelled and failed ones included: how long each statement took and what this
    // connection read, by table, since it was opened. The counters come from the monitoring tables, which
    // show a connection its own numbers; they are read in a new transaction, after the one of the file.
    private static void AppendRun(FbConnection connection, string path, RunLog run, ExportOutcome outcome)
    {
        var text = new StringBuilder();
        text.Append(PlanRule).Append('\n');
        text.Append("After the run: ").Append(outcome.Status switch
        {
            ExportStatus.Ok => "ok",
            ExportStatus.Cancelled => "cancelled",
            _ => "failed",
        }).Append(", ").Append(Seconds(outcome.Seconds)).Append(" s in all\n");
        foreach (var item in run.Statements.Where(s => s.Prepared is not null || s.State != "done"))
        {
            text.Append("statement ").Append(item.Number).Append(": ").Append(item.State);
            if (item.Prepared is { } prepared)
            {
                text.Append(", prepare ").Append(Seconds(prepared.Seconds)).Append(" s");
            }

            if (item.ExecuteSeconds is { } execute)
            {
                text.Append(", execute ").Append(Seconds(execute)).Append(" s");
            }

            if (item.BaseName is not null && item.State != "not started")
            {
                if (item is { ExecuteSeconds: { } opened, TotalSeconds: { } total })
                {
                    text.Append(", fetch ").Append(Seconds(Math.Max(0, total - opened))).Append(" s");
                }

                text.Append(", rows ").Append(item.Rows.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            text.Append('\n');
        }

        try
        {
            using var transaction = connection.BeginTransaction(TransactionOptions(Isolation.ReadCommitted));
            using (var command = new FbCommand(IoSql, connection, transaction))
            using (var reader = command.ExecuteReader())
            {
                if (reader.Read())
                {
                    text.Append("\nPages of this connection: reads ").Append(Count(reader, 0))
                        .Append(", writes ").Append(Count(reader, 1))
                        .Append(", fetches ").Append(Count(reader, 2))
                        .Append(", marks ").Append(Count(reader, 3)).Append('\n');
                }
            }

            var tables = new List<string[]>();
            using (var command = new FbCommand(TablesSql, connection, transaction))
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    tables.Add([
                        Convert.ToString(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture) ?? "",
                        Count(reader, 1), Count(reader, 2), Count(reader, 3), Count(reader, 4), Count(reader, 5),
                    ]);
                }
            }

            transaction.Rollback();

            // The tables of the query first, the system ones the server read to prepare it after them.
            tables = [.. tables.Where(r => !IsSystemTable(r[0])), .. tables.Where(r => IsSystemTable(r[0]))];
            if (tables.Count > 0)
            {
                string[] header = ["table", "read in full", "read by index", "inserted", "updated", "deleted"];
                var width = Math.Max(header[0].Length, tables.Max(r => r[0].Length));
                text.Append("\nRecords of this connection by table (the system tables were read to prepare the statements):\n");
                foreach (var row in tables.Prepend(header))
                {
                    text.Append(row[0].PadRight(width));
                    for (var i = 1; i < row.Length; i++)
                    {
                        text.Append("  ").Append(row[i].PadLeft(Math.Max(header[i].Length, 13)));
                    }

                    text.Append('\n');
                }
            }
        }
        catch (Exception e) when (!IsFatal(e))
        {
            // No monitoring tables (Firebird 2.1 and older), no connection any more, or the server refused.
            text.Append("\n(no counters: ").Append(OneLine(e.Message)).Append(")\n");
        }

        try
        {
            File.AppendAllText(path, text.ToString(), Utf8NoBom);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The plans are there; the result of the file does not depend on this.
        }
    }

    private static bool IsSystemTable(string name) =>
        name.StartsWith("RDB$", StringComparison.Ordinal) || name.StartsWith("MON$", StringComparison.Ordinal)
        || name.StartsWith("SEC$", StringComparison.Ordinal);

    private static string Count(FbDataReader reader, int i) =>
        reader.IsDBNull(i) ? "0" : Convert.ToInt64(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture).ToString("N0", System.Globalization.CultureInfo.InvariantCulture).Replace(',', ' ');

    private static string Seconds(double value) => value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);


    // Firebird 4+, after the columns have been described with their real types. The server then sends as
    // text the values the driver cannot read in full: TIME / TIMESTAMP WITH TIME ZONE ("2026-11-22
    // 10:00:00.1234 Europe/Budapest" or "... +03:00"; the driver fails on zones given as an offset) and
    // INT128 with the NUMERIC / DECIMAL of more than 18 digits built on it (the driver reads those into a
    // .NET decimal, which holds 28 digits of the 38). The text is exact and keeps the scale and the zone.
    // Older servers have neither the statement nor the types.
    private static void WideTypesAsText(FbConnection connection)
    {
        Connector.SetBinds(connection, ["time zone to varchar", "int128 to varchar", "numeric(38) to varchar"]);
    }

    private sealed record ServerInfo(string? Time, string? EngineVersion, string? User, bool? Compressed);

    private const string ServerInfoSql =
        "select localtimestamp, rdb$get_context('SYSTEM', 'ENGINE_VERSION'), current_user";

    // WIRE_COMPRESSED is there from Firebird 3.0.4; an older server refuses the name, and is asked without it.
    private static ServerInfo ReadServerInfo(FbConnection connection, FbTransaction transaction)
    {
        try
        {
            return ReadServerInfo(connection, transaction, ServerInfoSql + ", rdb$get_context('SYSTEM', 'WIRE_COMPRESSED') from rdb$database");
        }
        catch (FbException)
        {
            return ReadServerInfo(connection, transaction, ServerInfoSql + " from rdb$database");
        }
    }

    private static ServerInfo ReadServerInfo(FbConnection connection, FbTransaction transaction, string sql)
    {
        using var command = new FbCommand(sql, connection, transaction);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return new ServerInfo(null, null, null, null);
        }

        bool? compressed = reader.FieldCount > 3 && reader.GetValue(3) is string text
            ? text.Trim().Equals("TRUE", StringComparison.OrdinalIgnoreCase)
            : null;
        return new ServerInfo(
            ValueFormatter.Format(reader.GetValue(0), "TIMESTAMP", null),
            ValueFormatter.Format(reader.GetValue(1), "VARCHAR", null),
            ValueFormatter.Format(reader.GetValue(2), "VARCHAR", null),
            compressed);
    }

    private static void WriteMeta(
        string path,
        string name,
        SqlStatement statement,
        IReadOnlyList<ColumnInfo> columns,
        long rows,
        DateTime started,
        DateTime finished,
        Isolation isolation,
        ServerInfo server,
        StatementRun item)
    {
        using var stream = File.Create(path);
        using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions
        {
            Indented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }))
        {
            json.WriteStartObject();
            json.WriteString("fbtab", AppVersion.Value);
            json.WriteString("file", name + ".tsv");
            json.WriteStartObject("format");
            json.WriteString("encoding", "UTF-8");
            json.WriteString("separator", "\t");
            json.WriteString("null", TsvWriter.Null);
            json.WriteString("escapes", "\\\\ \\t \\n \\r");
            json.WriteBoolean("header", true);
            json.WriteEndObject();
            json.WriteNumber("rows", rows);
            json.WriteString("started", started.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"));
            json.WriteString("finished", finished.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"));
            json.WriteStartObject("seconds");
            if (item.Prepared is { } prepared)
            {
                json.WriteNumber("prepare", Math.Round(prepared.Seconds, 3));
            }

            if (item is { ExecuteSeconds: { } execute, TotalSeconds: { } total })
            {
                json.WriteNumber("execute", Math.Round(execute, 3));
                json.WriteNumber("fetch", Math.Round(Math.Max(0, total - execute), 3));
            }

            json.WriteEndObject();
            json.WriteStartObject("server");
            json.WriteString("time", server.Time);
            json.WriteString("engine", server.EngineVersion);
            json.WriteString("user", server.User);
            if (server.Compressed is { } compressed)
            {
                json.WriteBoolean("compressed", compressed);
            }

            json.WriteEndObject();
            json.WriteString("isolation", isolation == Isolation.Snapshot ? "snapshot" : "read-committed");
            json.WriteNumber("line", statement.Line);
            json.WriteString("sql", statement.Text);
            json.WriteStartArray("columns");
            foreach (var column in columns)
            {
                json.WriteStartObject();
                json.WriteString("name", column.Name);
                json.WriteString("type", column.Type);
                if (column.Length is { } length)
                {
                    json.WriteNumber("length", length);
                }

                if (column.Scale is { } scale)
                {
                    json.WriteNumber("scale", scale);
                }

                if (column.Nullable is { } nullable)
                {
                    json.WriteBoolean("nullable", nullable);
                }

                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }

        stream.WriteByte((byte)'\n');
    }

    private static FbTransactionOptions TransactionOptions(Isolation isolation) => new()
    {
        TransactionBehavior = isolation == Isolation.Snapshot
            ? FbTransactionBehavior.Read | FbTransactionBehavior.Concurrency | FbTransactionBehavior.NoWait
            : FbTransactionBehavior.Read | FbTransactionBehavior.ReadCommitted | FbTransactionBehavior.RecVersion | FbTransactionBehavior.NoWait,
    };

    /// <summary>SQLSTATE class 08: the connection itself is gone, as opposed to a failed statement.</summary>
    private static bool IsConnectionLost(FbException e) =>
        e.SQLSTATE is { Length: 5 } state && state.StartsWith("08", StringComparison.Ordinal);

    private static string Head(string text)
    {
        var words = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return words.Length <= 60 ? words : words[..60] + "...";
    }

    private static string? OneLine(string? message) =>
        message is null ? null : string.Join(' ', message.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
