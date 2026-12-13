# fbtab

Runs `SELECT` statements from sql files against Firebird and writes real tab-separated files:
one line is one row, NULL is not the same as an empty string, and nothing depends on the locale.

Русская версия: [README.ru.md](README.ru.md).

```
fbtab --db server:alias --user REPORTS --out results  01_clients.sql 02_payments.sql
OK 01_clients rows=184203 sec=2.1
OK 02_payments rows=5120377 sec=48.9
```

## Why

`isql` output is made for reading on a screen: columns are padded or listed one per line, NULL looks
like text, a line break inside a value breaks the row, and numbers and dates come in isql's own
format. Turning that into data for pandas, DuckDB or a spreadsheet takes a parser per query.
fbtab writes a file those tools read as it is.

## What it does

- **Read only.** Each sql file runs on its own connection in a `READ ONLY` transaction that is rolled
  back at the end. Only `SELECT`, `WITH`, `EXECUTE BLOCK` and `EXECUTE PROCEDURE` are accepted; a file
  with anything else is refused before fbtab connects. With `--allow-dml` also `INSERT`, `UPDATE`,
  `DELETE` and `MERGE`, which a read-only transaction lets change temporary tables only (see
  "Temporary tables").
- **Scripts written for isql run as they are.** `SET TERM` is understood; `SET LIST`, `SET COUNT`,
  `SET HEADING` and other display settings are ignored.
- **All queries of a file are prepared before the first one runs**, so a typo in the last query
  shows up at once. `--prepare-only` stops there: mistakes and plans in seconds, nothing is run;
  all files then share one connection, which over a slow link saves seconds a file.
- **The plan of every statement is on disk before it runs**, and after the run the same file says how
  long each statement took and how many records the connection read from every table, in full and by
  index (see "The plan file"). A query that hangs or is cancelled leaves both behind.
- **Streams.** Rows go from the server to the file one by one; the size of the result does not matter.
- **No half-written results.** Data goes to `<name>.tsv.part` and is renamed to `<name>.tsv` only
  when the query has finished.
- **Connects where isql connects.** By default fbtab goes through `fbclient`, so every authentication
  plugin, wire encryption and compression setting that works for `isql` works here. `--managed`
  connects without fbclient (Srp and Legacy_Auth only).
- **The same output from any server.** fbtab asks the server for the real types, so `INT128`,
  `DECFLOAT`, `BOOLEAN` and time zones come out the same whether or not the server runs with
  `DataTypeCompatibility`.
- **The password is never on the command line and never stored**: it comes from `FBTAB_PASSWORD` or
  `ISC_PASSWORD`, or is typed in.

Firebird 3, 4 and 5 (the tests run on 5). Windows and Linux, x64.

## Usage

```
fbtab --db <database> --user <user> [options] <file.sql> [<file.sql> ...]

  --db <database>        host:alias, host/port:path, inet://host:port/path or a local path
  --user <user>          user name (default: ISC_USER)
  --role <role>          role
  --charset <name>       connection character set (default: UTF8)
  --fbclient <path>      fbclient library to connect through (default: FBTAB_FBCLIENT,
                         then the one next to fbtab, then the one the system finds)
  --managed              connect without fbclient
  --compress             compress the connection (see "Slow links")
  --allow-dml            also run INSERT, UPDATE, DELETE and MERGE (see "Temporary tables")
  --isolation <mode>     read-committed (default) or snapshot
  --prepare-only         prepare every statement and write the plans, run nothing
  --cancel-file <path>   cancel the running statement, as Ctrl+C does, when this file appears
  --out <dir>            where to write (default: current directory)
  --version, --help
```

One line per sql file goes to standard output, progress goes to standard error:

```
OK <name> rows=<n> sec=<s>
PREPARED <name> sec=<s>                      (with --prepare-only)
ERROR <name> <sqlstate or -> <message>
CANCELLED <name> rows=<n> sec=<s>
```

| Exit code | Meaning |
|---|---|
| 0 | every file was exported |
| 1 | at least one file failed (bad sql, refused statement); the other files were still run |
| 2 | no connection or wrong credentials; the run stops at that file |
| 3 | bad arguments, missing file, no password, fbclient cannot be loaded |
| 4 | cancelled with Ctrl+C or `--cancel-file`: the statement is cancelled on the server, the transaction rolled back |

`--cancel-file` is for a script that starts fbtab with its output redirected and cannot send Ctrl+C to
it: fbtab looks for the file twice a second and cancels when it appears. The file must not exist at
the start.

### Slow links

Over a slow or distant link most of the time goes into moving bytes, and query results compress well:
in a test over a link with a 100 ms round trip and 6 Mbit/s compression made an export four times
faster.

- With `--managed`, `--compress` switches compression on.
- Through fbclient the client library decides: put the line `WireCompression = true` into the
  `firebird.conf` next to fbclient (on Windows `zlib1.dll` has to be next to it as well). `--compress`
  then only checks: if the connection came out uncompressed, fbtab says so.

Prefer fbclient over a distant link when the result has BLOB columns: without it every BLOB value
costs two more requests to the server, while fbclient 5.0.3 or later gets small BLOBs together with
the row from a server of 5.0.3 or later.

Compression with `--managed` has a known bug in the driver
([FirebirdSQL/NETProvider#1293](https://github.com/FirebirdSQL/NETProvider/issues/1293)): on some links
the driver loses its place in the server's answer. fbtab then reports an error for that file and goes on.
If files fail only with `--managed --compress`, use fbclient: its compression does not have this problem.

The server has to allow compression too, which Firebird 3 and later do by default. Whether a connection was
compressed is in the meta.json (`server.compressed`). On a fast local network compression only costs
CPU: leave it off.

### Isolation

The default is `READ COMMITTED READ ONLY`: a long export does not hold back garbage collection on a
busy server, but two queries of one file may see slightly different moments. When they must see the
same moment, put this in the first comment lines of the file (or pass `--isolation snapshot`):

```sql
-- isolation: snapshot
select ...;
select ...;
```

### Temporary tables

To join the data with a list from outside (codes from a spreadsheet, a statement from a bank), load the
list into a global temporary table first. With `--allow-dml` the file can do it with plain statements:

```sql
delete from LIST;
insert into LIST (ID) values (101);
insert into LIST (ID) values (102);
select c.* from CLIENTS c join LIST l on l.ID = c.ID;
```

The transaction is still `READ ONLY`, so the server refuses the same statements on any ordinary table
(`attempted update during read-only transaction`), inside procedures and `EXECUTE BLOCK` too: only
temporary tables can change. Their rows go when the file's connection closes. The user needs the
right to write to the temporary table. INSERT, UPDATE, DELETE and MERGE give no file (a `RETURNING`
is ignored) and are not prepared in advance, unlike the queries: a list can be thousands of inserts,
and over a distant link every prepare is a round trip. An `EXECUTE BLOCK` without `RETURNS` writes to
temporary tables without `--allow-dml`.

## Output

For `report.sql` fbtab writes `report.tsv`, `report.meta.json` and `report.plan.txt`. A second and
third query in the same file give `report_2.tsv`, `report_3.tsv`, each with its own `.meta.json`; the
plan file is one for the sql file. Only statements that return rows are counted: an INSERT or an
`EXECUTE BLOCK` without `RETURNS` gives no file and takes no number.

### The tsv

UTF-8 without BOM, lines end with LF, the first line holds the column names, fields are separated by
a tab. Inside a value:

| In the data | In the file |
|---|---|
| NULL | `\N` |
| empty string | nothing |
| backslash | `\\` |
| tab | `\t` |
| line feed | `\n` |
| carriage return | `\r` |

This is the text format of PostgreSQL `COPY`. A line of the file is always exactly one row, so
`wc -l`, `grep`, `awk` and `split` work on it.

| Firebird type | Written as |
|---|---|
| SMALLINT, INTEGER, BIGINT, INT128 | digits |
| NUMERIC, DECIMAL | exact, with a point and all digits of the scale: `12.50`; all 38 digits of a NUMERIC(38) |
| DOUBLE PRECISION, FLOAT | shortest text that reads back to the same value: `0.1`, `1E+300` |
| DECFLOAT | plain number: `1.5` |
| DATE | `2026-11-22` |
| TIME | `09:10:00.1234` |
| TIMESTAMP | `2026-11-22 09:10:00.1234` |
| TIME / TIMESTAMP WITH TIME ZONE | the same followed by the zone as stored: `2026-11-22 10:00:00.1234 Europe/Budapest`, `10:00:00.0000 +03:00` |
| BOOLEAN | `true` / `false` |
| CHAR(n) | without the trailing spaces Firebird pads it with |
| VARCHAR, BLOB SUB_TYPE TEXT | the text |
| binary BLOB, CHARACTER SET OCTETS | hex: `0x0001FF` |

### Reading it

DuckDB:

```sql
select * from read_csv('report.tsv', delim = '\t', header = true, nullstr = '\N', quote = '', escape = '');
```

pandas:

```python
import csv, pandas as pd
df = pd.read_csv('report.tsv', sep='\t', na_values=['\\N'], keep_default_na=False, quoting=csv.QUOTE_NONE)
```

DuckDB guesses column types from the values and takes a hex value such as `0x0001FF` for a number:
for binary columns add `types = {'BIN': 'VARCHAR'}` (or `all_varchar = true`). In pandas `dtype=str`
does the same.

Both leave `\t`, `\n`, `\r` and `\\` inside text values as written. If the texts can contain tabs,
line breaks or backslashes, unescape those columns:

```python
import re
unescape = lambda s: re.sub(r'\\(.)', lambda m: {'t': '\t', 'n': '\n', 'r': '\r'}.get(m[1], m[1]), s)
```

### The meta.json

What was run and what came back: the sql text and its line in the file, row count, start and finish
time, server time, engine version, user, isolation, whether the connection was compressed, and for
every column its name, Firebird type,
length, scale and whether it can be NULL. `seconds` has the time by stage: `prepare`, `execute` (until
the cursor is open) and `fetch` (reading the rows). Firebird does most of the work, a sort included,
when the first row is asked for, so the time of the query itself is usually in `fetch`.

### The plan file

`report.plan.txt` is written as soon as the statements are prepared, before anything runs, so the plan
of a query that hangs is already there. For every statement: its number and line, the file it gives,
the plan the old way (`PLAN JOIN (...)`) and the detailed one (Firebird 3+). `INSERT ... VALUES` is
the exception: a list loaded into a temporary table can be thousands of them, and they have no plan.

After the run, a failed or cancelled one too, fbtab adds how it went:

```
After the run: ok, 12.4 s in all
statement 1: done, prepare 0.1 s, execute 0.0 s, fetch 12.2 s, rows 430

Pages of this connection: reads 1 180, writes 0, fetches 2 304 551, marks 0

Records of this connection by table (the system tables were read to prepare the statements):
table          read in full  read by index       inserted        updated        deleted
ORDER_LINES               0        418 220              0              0              0
CUSTOMERS           1 250 000              0              0              0              0
RDB$RELATIONS             0             31              0              0              0
```

The counters are those of the connection of this file since it was opened, taken from the monitoring
tables (`MON$IO_STATS`, `MON$TABLE_STATS`) in a new transaction after the one of the file; any user
sees them for its own connection. With several statements in a file they are for all of them together.
A table "read in full" a million times over is the first thing to look for in a slow query.

## What protects the database

1. The transaction is `READ ONLY`: Firebird itself refuses `INSERT`, `UPDATE`, `DELETE` and DDL in it,
   also inside `EXECUTE BLOCK` and inside procedures the query calls.
2. Statements are checked by their first words before anything is sent, so a script with `UPDATE` or
   `COMMIT` in it does not get as far as a connection.

One thing a read-only transaction still allows is writing to global temporary tables (both
`ON COMMIT DELETE ROWS` and `ON COMMIT PRESERVE ROWS`); such rows live at most until the file's
connection closes. Plain `INSERT`, `UPDATE`, `DELETE` and `MERGE` statements are refused by the check of
point 2 unless `--allow-dml` is given; with it, point 1 still keeps them off ordinary tables.

## Limits

- No parameters: the sql is run as written.
- Through fbclient one statement can be at most 65535 bytes of UTF-8, comments included: the driver
  passes its length as 16 bits. A longer one is refused before it is sent; `--managed` has no such limit.
- Through fbclient an expression whose type is a zero-length string and which can be NULL (for example
  `nullif('', X)`) is written as `\N` in both cases: the driver does not tell them apart. A plain `''`
  and real columns are not affected.
- CSV and Parquet output are planned, not done.

## Build

Needs the .NET 10 SDK.

```sh
dotnet build
dotnet test
scripts/publish.sh     # out/win-x64/fbtab.exe and out/linux-x64/fbtab: one file, no .NET needed
```

Without the variables below `dotnet test` runs the unit tests and skips the ones that need a server.

| Variable | For |
|---|---|
| `FBTAB_TEST_DB` | database the tests create and fill, e.g. `localhost/3055:/tmp/fbtab_test.fdb` (Firebird 4+) |
| `FBTAB_TEST_USER`, `FBTAB_TEST_PASSWORD` | default `SYSDBA` / `masterkey` |
| `FBTAB_TEST_FBCLIENT` | path to fbclient, for the tests that connect through it |

fbclient is not part of fbtab: take `fbclient.dll` (64-bit) and the files it needs from your Firebird
installation or from the Firebird zip kit, and put them next to `fbtab.exe` or point `--fbclient` at them.

## Authors

Written by [vmzubov](https://github.com/vmzubov) together with Claude (Anthropic), which is listed as
co-author in the commits.

## License

[MIT](LICENSE). fbtab uses [FirebirdSql.Data.FirebirdClient](https://github.com/FirebirdSQL/NETProvider) (MIT).
