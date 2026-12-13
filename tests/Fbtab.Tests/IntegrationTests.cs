using System.Text;
using System.Text.Json;
using FirebirdSql.Data.FirebirdClient;

namespace Fbtab.Tests;

/// <summary>
/// Needs a Firebird 4+ server: FBTAB_TEST_DB (host/port:path of a database the tests may create and
/// fill), FBTAB_TEST_USER, FBTAB_TEST_PASSWORD, and FBTAB_TEST_FBCLIENT for the tests through fbclient.
/// Without FBTAB_TEST_DB the tests are skipped.
/// </summary>
public sealed class IntegrationFactAttribute : FactAttribute
{
    public IntegrationFactAttribute(bool native = false)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FBTAB_TEST_DB")))
        {
            Skip = "FBTAB_TEST_DB is not set";
        }
        else if (native && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FBTAB_TEST_FBCLIENT")))
        {
            Skip = "FBTAB_TEST_FBCLIENT is not set";
        }
    }
}

public sealed class TestDatabase
{
    public const int ManyRows = 20_000;

    public static readonly string LongText = string.Concat(Enumerable.Repeat("строка с табом\tи переводом\nстроки\\ ", 20_000));

    public TestDatabase()
    {
        var db = Environment.GetEnvironmentVariable("FBTAB_TEST_DB");
        if (string.IsNullOrEmpty(db))
        {
            return;
        }

        Managed = new ConnectionSettings(
            DatabaseAddress.Parse(db),
            Environment.GetEnvironmentVariable("FBTAB_TEST_USER") ?? "SYSDBA",
            Environment.GetEnvironmentVariable("FBTAB_TEST_PASSWORD") ?? "masterkey");
        var library = Environment.GetEnvironmentVariable("FBTAB_TEST_FBCLIENT");
        Native = string.IsNullOrEmpty(library) ? null : Managed with { ClientLibrary = library };

        // WIN1251 on purpose: the connection is UTF8, so texts must arrive converted.
        Connector.RegisterCodePages();
        var create = new FbConnectionStringBuilder(Managed.BuildConnectionString()) { Charset = "WIN1251" };
        FbConnection.CreateDatabase(create.ToString(), pageSize: 8192, forcedWrites: false, overwrite: true);
        using var connection = Connector.Open(Managed);
        Run(connection, """
            create table T (
              ID integer not null primary key,
              SI smallint, BI bigint, I128 int128,
              N numeric(18, 2), N4 numeric(9, 4), N38 numeric(38, 2), DP double precision, FL float, DF decfloat(34),
              D date, TM time, TS timestamp, TSTZ timestamp with time zone, TMTZ time with time zone,
              BO boolean,
              C char(10), VC varchar(100), TXT blob sub_type text,
              BIN blob sub_type binary, OCT varchar(8) character set octets, UUID char(16) character set octets)
            """);
        Run(connection, "create table MANY (ID integer not null primary key, NAME varchar(50))");
        Run(connection, "create table GUARD (ID integer)");
        Run(connection, "create global temporary table LIST (ID integer, S varchar(20)) on commit preserve rows");
        Run(connection, "create global temporary table LIST_TX (ID integer) on commit delete rows");
        Run(connection, """
            insert into T values (1, -32768, 9223372036854775807, 170141183460469231731687303715884105727,
              12.5, -0.0001, 12345678901234567890123456789012345.1, 0.1, 1.5, 1.5,
              '2026-11-22', '09:10:00.1234', '2026-11-22 09:10:00.1234',
              '2026-11-22 10:00:00.1234 Europe/Budapest', '10:00:00 +03:00',
              true,
              'ab', 'Привет, мир', 'первая' || ascii_char(9) || 'вторая' || ascii_char(13) || ascii_char(10) || 'третья\',
              x'0001FF', x'DEADBEEF', x'000102030405060708090A0B0C0D0E0F')
            """);
        Run(connection, "insert into T (ID, C, VC, TXT, BO) values (2, '', '', '', false)");
        Run(connection, "insert into T (ID) values (3)");
        Run(connection, "insert into T (ID, VC) values (4, '\\N')");
        using (var command = new FbCommand("insert into T (ID, TXT) values (5, @t)", connection))
        {
            command.Parameters.AddWithValue("t", LongText);
            command.ExecuteNonQuery();
        }

        Run(connection, $"""
            execute block as
              declare i integer = 0;
            begin
              while (i < {ManyRows}) do
              begin
                insert into MANY values (:i, 'имя ' || :i);
                i = i + 1;
              end
            end
            """);
    }

    public ConnectionSettings? Managed { get; }

    public ConnectionSettings? Native { get; }

    private static void Run(FbConnection connection, string sql)
    {
        using var command = new FbCommand(sql, connection);
        command.ExecuteNonQuery();
    }
}

public sealed class IntegrationTests : IClassFixture<TestDatabase>, IDisposable
{
    private readonly TestDatabase _db;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fbtab-tests-" + Guid.NewGuid().ToString("N"));

    public IntegrationTests(TestDatabase db)
    {
        _db = db;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Sql(string name, string text)
    {
        var path = Path.Combine(_dir, name + ".sql");
        File.WriteAllText(path, text, new UTF8Encoding(false));
        return path;
    }

    private static List<string?[]> ReadTsv(string path) =>
        File.ReadAllText(path, Encoding.UTF8).TrimEnd('\n').Split('\n')
            .Select(line => line.Split('\t').Select(TsvWriter.Unescape).ToArray())
            .ToList();

    private ExportOutcome Export(ConnectionSettings settings, string outName, string sqlPath, CancellationToken cancel = default) =>
        new Exporter(settings, Path.Combine(_dir, outName)).ExportFile(sqlPath, cancel);

    private ExportOutcome ExportDml(ConnectionSettings settings, string outName, string sqlPath) =>
        new Exporter(settings, Path.Combine(_dir, outName), allowDml: true).ExportFile(sqlPath);

    private const string AllTypes = "select * from T order by ID;";

    private void CheckAllTypes(ConnectionSettings settings, string outName)
    {
        var outcome = Export(settings, outName, Sql("types", AllTypes));
        Assert.Equal(ExportStatus.Ok, outcome.Status);
        Assert.Equal(5, outcome.Rows);

        var path = Path.Combine(_dir, outName, "types.tsv");
        Assert.Equal([path], outcome.Files);
        Assert.False(File.Exists(path + ".part"));

        var bytes = File.ReadAllBytes(path);
        Assert.NotEqual(0xEF, bytes[0]);
        Assert.DoesNotContain((byte)'\r', bytes);
        Assert.Equal(6, bytes.Count(b => b == (byte)'\n'));

        var rows = ReadTsv(path);
        Assert.Equal(
            ["ID", "SI", "BI", "I128", "N", "N4", "N38", "DP", "FL", "DF", "D", "TM", "TS", "TSTZ", "TMTZ", "BO", "C", "VC", "TXT", "BIN", "OCT", "UUID"],
            rows[0]);
        Assert.Equal(
            [
                "1", "-32768", "9223372036854775807", "170141183460469231731687303715884105727",
                "12.50", "-0.0001", "12345678901234567890123456789012345.10", "0.1", "1.5", "1.5",
                "2026-11-22", "09:10:00.1234", "2026-11-22 09:10:00.1234",
                "2026-11-22 10:00:00.1234 Europe/Budapest", "10:00:00.0000 +03:00",
                "true",
                "ab", "Привет, мир", "первая\tвторая\r\nтретья\\",
                "0x0001FF", "0xDEADBEEF", "0x000102030405060708090A0B0C0D0E0F",
            ],
            rows[1]);

        // Row 2: empty strings are empty, not NULL; an empty CHAR(10) is ten spaces in Firebird and is trimmed.
        Assert.Equal("", rows[2][16]);
        Assert.Equal("", rows[2][17]);
        Assert.Equal("", rows[2][18]);
        Assert.Equal("false", rows[2][15]);
        Assert.Null(rows[2][1]);

        // Row 3: everything but the key is NULL.
        Assert.All(rows[3].Skip(1), Assert.Null);

        // Row 4: the two characters \N as a value are not NULL.
        Assert.Equal("\\N", rows[4][17]);

        // Row 5: a long text with tabs and line breaks stays one line and comes back whole.
        Assert.Equal(TestDatabase.LongText, rows[5][18]);

        using var meta = JsonDocument.Parse(File.ReadAllText(Path.Combine(_dir, outName, "types.meta.json")));
        var root = meta.RootElement;
        Assert.Equal(5, root.GetProperty("rows").GetInt64());
        Assert.Equal("read-committed", root.GetProperty("isolation").GetString());
        var columns = root.GetProperty("columns").EnumerateArray().ToDictionary(c => c.GetProperty("name").GetString()!);
        Assert.Equal("NUMERIC", columns["N"].GetProperty("type").GetString());
        Assert.Equal(2, columns["N"].GetProperty("scale").GetInt32());
        Assert.Equal("INT128", columns["I128"].GetProperty("type").GetString());
        Assert.Equal("NUMERIC", columns["N38"].GetProperty("type").GetString());
        Assert.Equal(2, columns["N38"].GetProperty("scale").GetInt32());
        Assert.Equal("BOOLEAN", columns["BO"].GetProperty("type").GetString());
        Assert.Equal("DECFLOAT", columns["DF"].GetProperty("type").GetString());
        Assert.Equal("TIMESTAMP WITH TIME ZONE", columns["TSTZ"].GetProperty("type").GetString());
        Assert.Equal("TIME WITH TIME ZONE", columns["TMTZ"].GetProperty("type").GetString());
        Assert.Equal("BLOB SUB_TYPE TEXT", columns["TXT"].GetProperty("type").GetString());
        Assert.Equal("DATE", columns["D"].GetProperty("type").GetString());
        Assert.False(columns["ID"].GetProperty("nullable").GetBoolean());
        Assert.True(columns["VC"].GetProperty("nullable").GetBoolean());
    }

    [IntegrationFact]
    public void AllTypesManaged() => CheckAllTypes(_db.Managed!, "managed");

    [IntegrationFact(native: true)]
    public void AllTypesThroughFbclient() => CheckAllTypes(_db.Native!, "native");

    [IntegrationFact(native: true)]
    public void BothModesWriteTheSameBytes()
    {
        var sql = Sql("same", AllTypes + "\nselect * from MANY order by ID;");
        Assert.Equal(ExportStatus.Ok, Export(_db.Managed!, "m", sql).Status);
        Assert.Equal(ExportStatus.Ok, Export(_db.Native!, "n", sql).Status);
        foreach (var name in new[] { "same.tsv", "same_2.tsv" })
        {
            Assert.Equal(File.ReadAllBytes(Path.Combine(_dir, "m", name)), File.ReadAllBytes(Path.Combine(_dir, "n", name)));
        }
    }

    private void CheckEmptyLiterals(ConnectionSettings settings, string outName)
    {
        var sql = Sql("empty", "select '' E, cast('' as varchar(5)) V, cast('' as char(3)) C, '' || '' K, cast(null as varchar(5)) N from rdb$database;");
        var outcome = Export(settings, outName, sql);
        Assert.Equal(ExportStatus.Ok, outcome.Status);
        Assert.Equal(["", "", "", "", null], ReadTsv(outcome.Files[0])[1]);
    }

    [IntegrationFact]
    public void EmptyLiteralIsNotNull() => CheckEmptyLiterals(_db.Managed!, "emptym");

    [IntegrationFact(native: true)]
    public void EmptyLiteralIsNotNullThroughFbclient() => CheckEmptyLiterals(_db.Native!, "emptyn");

    [IntegrationFact(native: true)]
    public void FbclientGetsThePasswordWithoutIscPasswordSet()
    {
        Assert.True(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ISC_PASSWORD")));
        Assert.Equal(ExportStatus.Ok, Export(_db.Native!, "pw", Sql("pw", "select 1 from rdb$database;")).Status);
        Assert.True(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ISC_PASSWORD")));
    }

    [IntegrationFact]
    public void SeveralQueriesGiveNumberedFiles()
    {
        var sql = Sql("multi", """
            set list on;
            select count(*) CNT from MANY;
            set term ^ ;
            execute block returns (I integer) as
            begin
              I = 1; suspend;
              I = 2; suspend;
            end^
            set term ; ^
            select ID, NAME from MANY where ID < 3 order by ID;
            """);
        var outcome = Export(_db.Managed!, "multi", sql);
        Assert.Equal(ExportStatus.Ok, outcome.Status);
        Assert.Equal(1 + 2 + 3, outcome.Rows);
        Assert.Equal(["multi.tsv", "multi_2.tsv", "multi_3.tsv"], outcome.Files.Select(Path.GetFileName));
        Assert.Equal(TestDatabase.ManyRows.ToString(), ReadTsv(outcome.Files[0])[1][0]);
        Assert.Equal(["I", "1", "2"], ReadTsv(outcome.Files[1]).Select(r => r[0]));
        Assert.Equal("имя 2", ReadTsv(outcome.Files[2])[3][1]);
    }

    [IntegrationFact]
    public void ManyRowsAreAllWritten()
    {
        var outcome = Export(_db.Managed!, "many", Sql("many", "select ID, NAME from MANY order by ID;"));
        Assert.Equal(TestDatabase.ManyRows, outcome.Rows);
        var rows = ReadTsv(outcome.Files[0]);
        Assert.Equal(TestDatabase.ManyRows + 1, rows.Count);
        Assert.Equal($"имя {TestDatabase.ManyRows - 1}", rows[^1][1]);
    }

    [IntegrationFact]
    public void TransactionIsReadOnly()
    {
        var sql = Sql("write", """
            set term ^ ;
            execute block returns (I integer) as
            begin
              insert into GUARD values (1);
              I = 1; suspend;
            end^
            """);
        var outcome = Export(_db.Managed!, "write", sql);
        Assert.Equal(ExportStatus.Failed, outcome.Status);
        Assert.Contains("read-only", outcome.Message);
        Assert.False(File.Exists(Path.Combine(_dir, "write", "write.tsv")));

        var check = Export(_db.Managed!, "write", Sql("guard", "select count(*) from GUARD;"));
        Assert.Equal("0", ReadTsv(check.Files[0])[1][0]);
    }

    [IntegrationFact]
    public void DmlNeedsAllowDmlAndIsRefusedBeforeConnecting()
    {
        var wrong = _db.Managed! with { Password = "wrong password" };
        var outcome = Export(wrong, "nodml", Sql("nodml", "insert into LIST values (1, 'a');\nselect * from LIST;"));
        Assert.Equal(ExportStatus.Failed, outcome.Status);
        Assert.StartsWith("line 1:", outcome.Message);
        Assert.Contains("--allow-dml", outcome.Message);
    }

    private const string LoadList = """
        -- a list loaded into a temporary table and joined with the data
        delete from LIST;
        insert into LIST values (1, 'один');
        insert into LIST values (2, 'два');
        update LIST set S = S || '!' where ID = 2;
        insert into LIST values (-7, 'нет в MANY');
        insert into LIST_TX values (1);
        select L.ID, L.S, M.NAME from LIST L join MANY M on M.ID = L.ID order by L.ID;
        select count(*) CNT from LIST_TX;
        """;

    private void CheckDmlIntoTemporaryTables(ConnectionSettings settings, string outName)
    {
        var outcome = ExportDml(settings, outName, Sql("list", LoadList));
        Assert.Equal(ExportStatus.Ok, outcome.Status);

        // Only the statements that return rows give files, numbered among themselves.
        Assert.Equal(["list.tsv", "list_2.tsv"], outcome.Files.Select(Path.GetFileName));
        Assert.Equal(3, outcome.Rows);
        Assert.Equal(
            [["ID", "S", "NAME"], ["1", "один", "имя 1"], ["2", "два!", "имя 2"]],
            ReadTsv(outcome.Files[0]));
        Assert.Equal("1", ReadTsv(outcome.Files[1])[1][0]);

        using var meta = JsonDocument.Parse(File.ReadAllText(Path.Combine(_dir, outName, "list.meta.json")));
        Assert.Equal(8, meta.RootElement.GetProperty("line").GetInt32());
    }

    [IntegrationFact]
    public void DmlIntoTemporaryTablesManaged() => CheckDmlIntoTemporaryTables(_db.Managed!, "dml_managed");

    [IntegrationFact(native: true)]
    public void DmlIntoTemporaryTablesNative() => CheckDmlIntoTemporaryTables(_db.Native!, "dml_native");

    [IntegrationFact]
    public void DmlIntoATableIsRefusedByTheServer()
    {
        var outcome = ExportDml(_db.Managed!, "dmltable", Sql("dmltable", "insert into LIST values (1, 'a');\ninsert into GUARD values (1);\nselect 1 X from rdb$database;"));
        Assert.Equal(ExportStatus.Failed, outcome.Status);
        Assert.StartsWith("line 2:", outcome.Message);
        Assert.Contains("read-only", outcome.Message);
        Assert.Empty(outcome.Files);

        var check = Export(_db.Managed!, "dmltable", Sql("guard2", "select count(*) from GUARD;"));
        Assert.Equal("0", ReadTsv(check.Files[0])[1][0]);
    }

    [IntegrationFact]
    public void BlockWithoutRowsGivesNoFileAndDoesNotTakeANumber()
    {
        var sql = Sql("block", """
            set term ^ ;
            execute block as begin delete from LIST; insert into LIST values (5, 'x'); end^
            set term ; ^
            select count(*) CNT from LIST;
            """);
        var outcome = Export(_db.Managed!, "block", sql);
        Assert.Equal(ExportStatus.Ok, outcome.Status);
        Assert.Equal(["block.tsv"], outcome.Files.Select(Path.GetFileName));
        Assert.Equal("1", ReadTsv(outcome.Files[0])[1][0]);
    }

    [IntegrationFact]
    public void ForbiddenStatementStopsTheFileBeforeConnecting()
    {
        var wrong = _db.Managed! with { Password = "wrong password" };
        var outcome = Export(wrong, "forbidden", Sql("forbidden", "select 1 from rdb$database;\ncommit;"));
        Assert.Equal(ExportStatus.Failed, outcome.Status);
        Assert.StartsWith("line 2:", outcome.Message);
    }

    [IntegrationFact]
    public void MistakeInLaterQueryIsFoundBeforeTheFirstRuns()
    {
        var outcome = Export(_db.Managed!, "late", Sql("late", "select ID from MANY;\n\nselect NO_SUCH_COLUMN from MANY;"));
        Assert.Equal(ExportStatus.Failed, outcome.Status);
        Assert.Equal("42000", outcome.SqlState);
        Assert.StartsWith("line 3:", outcome.Message);
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "late")));
    }

    [IntegrationFact]
    public void RuntimeErrorLeavesPartFileAndNoTsv()
    {
        var outcome = Export(_db.Managed!, "runtime", Sql("runtime", "select ID, 1 / (ID - 10000) X from MANY order by ID;"));
        Assert.Equal(ExportStatus.Failed, outcome.Status);
        Assert.StartsWith("22", outcome.SqlState);
        Assert.False(File.Exists(Path.Combine(_dir, "runtime", "runtime.tsv")));
        Assert.True(File.Exists(Path.Combine(_dir, "runtime", "runtime.tsv.part")));
    }

    [IntegrationFact]
    public void WrongPasswordIsConnectionFailure()
    {
        var wrong = _db.Managed! with { Password = "wrong password" };
        var outcome = Export(wrong, "wrong", Sql("wrong", "select 1 from rdb$database;"));
        Assert.Equal(ExportStatus.ConnectionFailed, outcome.Status);
        Assert.Equal("28000", outcome.SqlState);
    }

    [IntegrationFact(native: true)]
    public void WrongPasswordThroughFbclientIsConnectionFailure()
    {
        var wrong = _db.Native! with { Password = "wrong password" };
        Assert.Equal(ExportStatus.ConnectionFailed, Export(wrong, "wrongn", Sql("wrongn", "select 1 from rdb$database;")).Status);
    }

    [IntegrationFact]
    public void IsolationHeaderGivesSnapshot()
    {
        var outcome = Export(_db.Managed!, "snap", Sql("snap", "-- isolation: snapshot\nselect rdb$get_context('SYSTEM', 'ISOLATION_LEVEL') L from rdb$database;"));
        Assert.Equal(ExportStatus.Ok, outcome.Status);
        Assert.Equal("SNAPSHOT", ReadTsv(outcome.Files[0])[1][0]);
        using var meta = JsonDocument.Parse(File.ReadAllText(Path.Combine(_dir, "snap", "snap.meta.json")));
        Assert.Equal("snapshot", meta.RootElement.GetProperty("isolation").GetString());
    }

    [IntegrationFact]
    public void DefaultIsReadCommittedReadOnly()
    {
        var outcome = Export(_db.Managed!, "rc", Sql("rc", "select rdb$get_context('SYSTEM', 'ISOLATION_LEVEL') L, rdb$get_context('SYSTEM', 'READ_ONLY') RO from rdb$database;"));
        Assert.Equal(["READ COMMITTED", "TRUE"], ReadTsv(outcome.Files[0])[1]);
    }

    [IntegrationFact]
    public void CompressedConnectionGivesTheSameBytes()
    {
        var sql = Sql("zip", AllTypes + "\nselect * from MANY order by ID;");
        Assert.Equal(ExportStatus.Ok, Export(_db.Managed!, "plain", sql).Status);
        var warnings = new List<string>();
        var exporter = new Exporter(_db.Managed! with { Compress = true }, Path.Combine(_dir, "zip")) { Warning = warnings.Add };
        Assert.Equal(ExportStatus.Ok, exporter.ExportFile(sql).Status);
        Assert.Empty(warnings);
        foreach (var name in new[] { "zip.tsv", "zip_2.tsv" })
        {
            Assert.Equal(File.ReadAllBytes(Path.Combine(_dir, "plain", name)), File.ReadAllBytes(Path.Combine(_dir, "zip", name)));
        }

        using var meta = JsonDocument.Parse(File.ReadAllText(Path.Combine(_dir, "zip", "zip.meta.json")));
        Assert.True(meta.RootElement.GetProperty("server").GetProperty("compressed").GetBoolean());
    }

    /// <summary>Runs an export through a relay that spoils the server's answers; a hung export fails the test.</summary>
    private ExportOutcome ExportThrough(Relay relay, bool compress, string outName, string sqlPath)
    {
        var settings = _db.Managed! with
        {
            Address = _db.Managed!.Address with { Host = "127.0.0.1", Port = relay.Port },
            Compress = compress,
        };
        var export = Task.Run(() => Export(settings, outName, sqlPath));
        Assert.True(export.Wait(TimeSpan.FromSeconds(60)), "the export hangs");
        return export.Result;
    }

    private Relay RelayToServer(int pieceSize = 0, long breakAfter = -1) =>
        new(_db.Managed!.Address.Host ?? "localhost", _db.Managed!.Address.Port, pieceSize, breakAfter);

    private void CheckSameFiles(string expectedDir, string actualDir, params string[] names)
    {
        foreach (var name in names)
        {
            Assert.Equal(File.ReadAllBytes(Path.Combine(_dir, expectedDir, name)), File.ReadAllBytes(Path.Combine(_dir, actualDir, name)));
        }
    }

    [IntegrationFact]
    public void BrokenAnswerFailsTheFileInsteadOfCrashing()
    {
        var sql = Sql("broken", AllTypes + "\nselect * from MANY order by ID;");
        Assert.Equal(ExportStatus.Ok, Export(_db.Managed!, "whole", sql).Status);
        var failed = 0;
        foreach (var compress in new[] { false, true })
        {
            // From the first bytes of the handshake to the middle of the rows.
            foreach (var breakAfter in new long[] { 0, 10, 100, 500, 1000, 2000, 3000, 5000, 10_000, 50_000, 200_000 })
            {
                using var relay = RelayToServer(breakAfter: breakAfter);
                var outName = $"broken-{compress}-{breakAfter}";
                var outcome = ExportThrough(relay, compress, outName, sql);
                if (outcome.Status == ExportStatus.Ok)
                {
                    // Compressed, the whole answer can be shorter than the break point.
                    CheckSameFiles("whole", outName, "broken.tsv", "broken_2.tsv");
                    continue;
                }

                failed++;
                Assert.True(
                    outcome.Status is ExportStatus.Failed or ExportStatus.ConnectionFailed,
                    $"compress={compress}, break after {breakAfter}: {outcome.Status} {outcome.Message}");
                Assert.False(string.IsNullOrWhiteSpace(outcome.Message), $"compress={compress}, break after {breakAfter}: {outcome.Status} [{outcome.SqlState}] no message");
            }
        }

        Assert.True(failed >= 20, $"only {failed} exports were broken");
    }

    [IntegrationFact]
    public void AnswerInSmallPiecesNeverCrashes()
    {
        // With compression the driver can lose its place in an answer that comes in small pieces
        // (FirebirdSQL/NETProvider#1293) and then throws whatever it stumbles on. That may fail the file, but
        // when the export says OK the bytes must be right.
        var sql = Sql("pieces", "select * from T where ID < 5 order by ID;\nselect first 2000 * from MANY order by ID;");
        Assert.Equal(ExportStatus.Ok, Export(_db.Managed!, "whole", sql).Status);
        foreach (var compress in new[] { false, true })
        {
            using var relay = RelayToServer(pieceSize: 64);
            var outName = $"pieces-{compress}";
            var outcome = ExportThrough(relay, compress, outName, sql);
            if (outcome.Status == ExportStatus.Ok)
            {
                CheckSameFiles("whole", outName, "pieces.tsv", "pieces_2.tsv");
            }
            else
            {
                Assert.True(compress, $"without compression: {outcome.Status} {outcome.Message}");
                Assert.True(
                    outcome.Status is ExportStatus.Failed or ExportStatus.ConnectionFailed,
                    $"{outcome.Status} {outcome.Message}");
                Assert.False(string.IsNullOrWhiteSpace(outcome.Message), $"{outcome.Status} [{outcome.SqlState}] no message");
            }
        }
    }

    // Firebird 4+ names are up to 63 characters; the driver used to copy them into 32-byte fields.
    private const string LongNames =
        "select 1 \"КОЛИЧЕСТВО СТРОК В ЗАКАЗЕ\", 2 \"в т.ч. ДОПОЛНИТЕЛЬНЫЕ\", ID A_VERY_LONG_ALIAS_OF_MORE_THAN_THIRTY_TWO_CHARACTERS from MANY where ID < 3 order by ID;";

    private void CheckLongNames(ConnectionSettings settings, string outName)
    {
        var outcome = Export(settings, outName, Sql("names", LongNames));
        Assert.Equal(ExportStatus.Ok, outcome.Status);
        var rows = ReadTsv(Path.Combine(_dir, outName, "names.tsv"));
        Assert.Equal(["КОЛИЧЕСТВО СТРОК В ЗАКАЗЕ", "в т.ч. ДОПОЛНИТЕЛЬНЫЕ", "A_VERY_LONG_ALIAS_OF_MORE_THAN_THIRTY_TWO_CHARACTERS"], rows[0]);
        Assert.Equal(["1", "2", "2"], rows[3]);
    }

    [IntegrationFact]
    public void LongColumnNamesManaged() => CheckLongNames(_db.Managed!, "namesm");

    [IntegrationFact(native: true)]
    public void LongColumnNamesThroughFbclient() => CheckLongNames(_db.Native!, "namesn");

    // More names than one answer of the server holds: they are asked for in several goes.
    [IntegrationFact(native: true)]
    public void ManyLongColumnNamesThroughFbclient()
    {
        var names = Enumerable.Range(1, 700).Select(i => $"КОЛОНКА С ДЛИННЫМ ИМЕНЕМ НОМЕР {i:0000} ДЛЯ ПРОВЕРКИ").ToArray();
        var sql = "select " + string.Join(",\n", names.Select((n, i) => $"{i} \"{n}\"")) + "\nfrom rdb$database;";
        var outcome = Export(_db.Native!, "manynames", Sql("manynames", sql));
        Assert.Equal(ExportStatus.Ok, outcome.Status);
        var rows = ReadTsv(Path.Combine(_dir, "manynames", "manynames.tsv"));
        Assert.Equal(names, rows[0]);
        Assert.Equal("699", rows[1][699]);
    }

    [IntegrationFact(native: true)]
    public void StatementOverTheFbclientLimitIsRefusedInPlainWords()
    {
        var sql = Sql("huge", "select 1 from rdb$database /* " + new string('ж', 33_000) + " */;");
        var outcome = Export(_db.Native!, "huge", sql);
        Assert.Equal(ExportStatus.Failed, outcome.Status);
        Assert.Contains("through fbclient at most 65535", outcome.Message);
        Assert.Equal(ExportStatus.Ok, Export(_db.Managed!, "hugem", sql).Status);

        // Just under the limit goes through.
        var fits = Sql("fits", "select 1 from rdb$database /* " + new string('ж', 32_000) + " */;");
        Assert.Equal(ExportStatus.Ok, Export(_db.Native!, "fits", fits).Status);
    }

    [IntegrationFact(native: true)]
    public void ProcedureWithLongOutputNamesThroughFbclient()
    {
        var sql = Sql("block", """
            set term ^ ;
            execute block returns ("ОЧЕНЬ ДЛИННОЕ ИМЯ КОЛОНКИ БЛОКА" varchar(20)) as
            begin
              "ОЧЕНЬ ДЛИННОЕ ИМЯ КОЛОНКИ БЛОКА" = 'да';
              suspend;
            end^
            """);
        var outcome = Export(_db.Native!, "blockn", sql);
        Assert.Equal(ExportStatus.Ok, outcome.Status);
        Assert.Equal(
            [["ОЧЕНЬ ДЛИННОЕ ИМЯ КОЛОНКИ БЛОКА"], ["да"]],
            ReadTsv(Path.Combine(_dir, "blockn", "block.tsv")));
    }

    private void CheckPlanFile(ConnectionSettings settings, string outName)
    {
        var sql = Sql("plan", """
            -- two statements: the plan of each is in the file
            select count(*) C from MANY;

            select NAME from MANY where ID = 7;
            """);
        var outcome = Export(settings, outName, sql);
        Assert.Equal(ExportStatus.Ok, outcome.Status);
        var text = File.ReadAllText(Path.Combine(_dir, outName, "plan.plan.txt"), Encoding.UTF8);
        Assert.DoesNotContain('\r', text);
        Assert.Contains("statement 1, line 2 -> plan.tsv", text);
        Assert.Contains("PLAN (MANY NATURAL)", text);
        Assert.Contains("Table \"MANY\" Full Scan", text);
        Assert.Contains("statement 2, line 4 -> plan_2.tsv", text);
        Assert.Contains("Unique Scan", text);

        // After the run: the time of each statement and what the connection read.
        var after = text[text.IndexOf("After the run: ok", StringComparison.Ordinal)..];
        Assert.Contains("statement 1: done, prepare ", after);
        Assert.Contains("statement 2: done, prepare ", after);
        Assert.Contains(", rows 1", after);
        Assert.Contains("Pages of this connection: reads ", after);
        var many = after.Split('\n').Single(l => l.StartsWith("MANY ", StringComparison.Ordinal))
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("20000", many[1] + many[2]);   // read in full: "20 000"
        Assert.Equal("1", many[3]);                 // read by index
        Assert.True(after.IndexOf("\nMANY ", StringComparison.Ordinal) < after.IndexOf("\nRDB$", StringComparison.Ordinal));

        using var meta = JsonDocument.Parse(File.ReadAllText(Path.Combine(_dir, outName, "plan.meta.json")));
        var seconds = meta.RootElement.GetProperty("seconds");
        Assert.True(seconds.GetProperty("prepare").GetDouble() >= 0);
        Assert.True(seconds.GetProperty("execute").GetDouble() >= 0);
        Assert.True(seconds.GetProperty("fetch").GetDouble() >= 0);
    }

    [IntegrationFact]
    public void PlanFileHasPlansAndCountersManaged() => CheckPlanFile(_db.Managed!, "planm");

    [IntegrationFact(native: true)]
    public void PlanFileHasPlansAndCountersThroughFbclient() => CheckPlanFile(_db.Native!, "plann");

    [IntegrationFact]
    public void DmlWithSelectHasAPlanAndPlainInsertDoesNot()
    {
        var sql = Sql("dmlplan", """
            insert into LIST values (1, 'a');
            insert into LIST select ID, NAME from MANY where ID between 10 and 19;
            select count(*) from LIST;
            """);
        var outcome = ExportDml(_db.Managed!, "dmlplan", sql);
        Assert.Equal(ExportStatus.Ok, outcome.Status);
        Assert.Equal([["COUNT"], ["11"]], ReadTsv(Path.Combine(_dir, "dmlplan", "dmlplan.tsv")));
        var text = File.ReadAllText(Path.Combine(_dir, "dmlplan", "dmlplan.plan.txt"), Encoding.UTF8);
        Assert.Contains("statement 1, line 1, no rows", text);
        Assert.Contains("(INSERT ... VALUES: not prepared in advance)", text);
        Assert.Contains("statement 2, line 2, no rows", text);
        Assert.Contains("PLAN (MANY INDEX (", text);
        Assert.Contains("statement 3, line 3 -> dmlplan.tsv", text);
        Assert.DoesNotContain("statement 1: ", text[text.IndexOf("After the run", StringComparison.Ordinal)..]);
    }

    [IntegrationFact]
    public void PrepareOnlyWritesPlansAndRunsNothing()
    {
        using var exporter = new Exporter(_db.Managed!, Path.Combine(_dir, "prep"), prepareOnly: true);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var outcome = exporter.ExportFile(Sql("prep", Slow));
        Assert.Equal(ExportStatus.Ok, outcome.Status);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"prepare took {watch.Elapsed}");
        Assert.Equal(0, outcome.Rows);
        Assert.Empty(outcome.Files);
        Assert.Equal(["prep.plan.txt"], Directory.GetFiles(Path.Combine(_dir, "prep")).Select(Path.GetFileName));
        var text = File.ReadAllText(Path.Combine(_dir, "prep", "prep.plan.txt"), Encoding.UTF8);
        Assert.Contains("PLAN ", text);
        Assert.DoesNotContain("After the run", text);
    }

    [IntegrationFact]
    public void PrepareOnlyFindsAMistake()
    {
        using var exporter = new Exporter(_db.Managed!, Path.Combine(_dir, "prepbad"), prepareOnly: true);
        var outcome = exporter.ExportFile(Sql("prepbad", "select ID from MANY;\n\nselect NAME, count(*) from MANY;"));
        Assert.Equal(ExportStatus.Failed, outcome.Status);
        Assert.StartsWith("line 3:", outcome.Message);
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "prepbad")));
    }

    [IntegrationFact]
    public void PrepareOnlyKeepsOneConnectionForAllFiles()
    {
        // Opening a connection over a slow link takes seconds: a package of many files is prepared on one.
        int Others()
        {
            using var look = Connector.Open(_db.Managed!);
            using var command = new FbCommand(
                "select count(*) from MON$ATTACHMENTS where MON$ATTACHMENT_ID <> current_connection and MON$REMOTE_PROTOCOL is not null",
                look);
            return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        }

        var before = Others();
        var exporter = new Exporter(_db.Managed!, Path.Combine(_dir, "prepone"), prepareOnly: true);
        Assert.Equal(ExportStatus.Ok, exporter.ExportFile(Sql("prepone1", "select ID from MANY;")).Status);
        Assert.Equal(ExportStatus.Failed, exporter.ExportFile(Sql("prepone2", "select NO_SUCH from MANY;")).Status);
        Assert.Equal(ExportStatus.Ok, exporter.ExportFile(Sql("prepone3", "select NAME from MANY;")).Status);
        Assert.Equal(before + 1, Others());
        exporter.Dispose();
        Assert.Equal(before, Others());
        Assert.True(File.Exists(Path.Combine(_dir, "prepone", "prepone3.plan.txt")));
    }

    [IntegrationFact]
    public void FailedRunKeepsThePlanAndSaysWhereItStopped()
    {
        var sql = Sql("failed", "select ID, 1 / (ID - 10000) X from MANY order by ID;\n\nselect 1 from rdb$database;");
        var outcome = Export(_db.Managed!, "failed", sql);
        Assert.Equal(ExportStatus.Failed, outcome.Status);
        var text = File.ReadAllText(Path.Combine(_dir, "failed", "failed.plan.txt"), Encoding.UTF8);
        Assert.Contains("PLAN ", text);
        var after = text[text.IndexOf("After the run: failed", StringComparison.Ordinal)..];
        Assert.Contains("statement 1: failed", after);
        Assert.Contains("statement 2: not started", after);
        Assert.Contains("\nMANY ", after);
    }

    private const string Slow = "select count(*) from MANY a, MANY b, MANY c;";

    private void CheckCancel(ConnectionSettings settings, string outName)
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(700));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var outcome = Export(settings, outName, Sql(outName, Slow), cancel.Token);
        Assert.Equal(ExportStatus.Cancelled, outcome.Status);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"cancel took {watch.Elapsed}");
        Assert.False(File.Exists(Path.Combine(_dir, outName, outName + ".tsv")));

        // The plan was on disk before the query started, and the counters were still read after the cancel.
        var text = File.ReadAllText(Path.Combine(_dir, outName, outName + ".plan.txt"), Encoding.UTF8);
        Assert.Contains("PLAN ", text);
        var after = text[text.IndexOf("After the run: cancelled", StringComparison.Ordinal)..];
        Assert.Contains("statement 1: cancelled", after);
        Assert.Contains("\nMANY ", after);
    }

    [IntegrationFact]
    public void CancelStopsRunningQuery() => CheckCancel(_db.Managed!, "cancel");

    [IntegrationFact(native: true)]
    public void CancelStopsRunningQueryThroughFbclient() => CheckCancel(_db.Native!, "canceln");
}
