using System.Reflection;
using System.Text;
using FirebirdSql.Data.FirebirdClient;

namespace Fbtab;

/// <summary>
/// Through fbclient the driver copies the names of every output column (name, alias, table, owner) into
/// the 32-byte fields of the old XSQLDA structure before the first row is read, and fails with
/// "The output byte buffer is too small" when a name is longer than that. Firebird 4+ gives names of up
/// to 63 characters, and a Cyrillic alias of 17 letters is already 33 bytes in UTF8. fbclient does not
/// read those fields of an output structure, so the driver's copies are cut to fit. The names in the
/// tsv header and in meta.json are taken earlier and stay whole.
/// </summary>
internal static class NativeNames
{
    private const int MaxBytes = 32;
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly FieldInfo? StatementField = typeof(FbCommand).GetField("_statement", Any);
    private static readonly string[] NameFields = ["_name", "_relation", "_owner", "_alias"];

    /// <summary>For a prepared command. Does nothing if the driver is not built the way this expects.</summary>
    public static void Shorten(FbCommand command)
    {
        try
        {
            var statement = StatementField?.GetValue(command);
            var fields = statement?.GetType().GetProperty("Fields", Any)?.GetValue(statement);
            if (fields is null)
            {
                return;
            }

            var type = fields.GetType();
            if (type.GetProperty("Count", Any)?.GetValue(fields) is not short count
                || type.GetProperty("Item", Any) is not { } item)
            {
                return;
            }

            for (var i = 0; i < count; i++)
            {
                var field = item.GetValue(fields, [i]);
                if (field is null)
                {
                    continue;
                }

                foreach (var name in NameFields)
                {
                    if (field.GetType().GetField(name, Any) is { } info
                        && info.GetValue(field) is string value
                        && Fit(value) is { } shorter)
                    {
                        info.SetValue(field, shorter);
                    }
                }
            }
        }
        catch (Exception e) when (e is TargetInvocationException or MemberAccessException or ArgumentException or InvalidCastException)
        {
            // A driver of another build: the names stay as they are, and so does its own limit.
        }
    }

    // Items of isc_dsql_sql_info and of its answer (ibase.h).
    private const byte InfoEnd = 1;
    private const byte InfoTruncated = 2;
    private const byte SqlSelect = 4;
    private const byte SqlDescribeVars = 7;
    private const byte SqlDescribeEnd = 8;
    private const byte SqlSqldaSeq = 9;
    private const byte SqlAlias = 19;
    private const byte SqlSqldaStart = 20;
    private const int InfoBuffer = 32000;

    /// <summary>
    /// The names of the output columns in full. Through fbclient the driver takes them from that same
    /// old structure, where the client library has already cut them to 31 bytes, in the middle of a
    /// letter if it comes to that. The statement itself knows them whole and tells when asked the newer
    /// way. For a prepared command; null if the driver or the server does not answer as expected, and the
    /// caller keeps the names it has.
    /// </summary>
    public static IReadOnlyList<string>? ReadFull(FbCommand command)
    {
        try
        {
            var statement = StatementField?.GetValue(command);
            if (statement is null)
            {
                return null;
            }

            var ask = FindMethod(statement.GetType(), "GetSqlInfo", [typeof(byte[]), typeof(int)]);
            var database = statement.GetType().GetProperty("Database", Any)?.GetValue(statement);
            var charset = database?.GetType().GetProperty("Charset", Any)?.GetValue(database);
            if (ask is null || charset?.GetType().GetProperty("Encoding", Any)?.GetValue(charset) is not Encoding encoding)
            {
                return null;
            }

            var names = new SortedDictionary<int, string>();
            var count = -1;
            var start = 1;
            while (count < 0 || names.Count < count)
            {
                // The answer may not fit: then it is asked again from the first column that is missing.
                byte[] items = [SqlSqldaStart, 2, (byte)(start & 0xFF), (byte)(start >> 8), SqlSelect, SqlDescribeVars, SqlSqldaSeq, SqlAlias, SqlDescribeEnd];
                if (ask.Invoke(statement, [items, InfoBuffer]) is not byte[] answer)
                {
                    return null;
                }

                var before = names.Count;
                if (!Parse(answer, encoding, names, ref count) || (names.Count == before && count != 0))
                {
                    return null;
                }

                start = names.Count == 0 ? 1 : names.Keys.Max() + 1;
            }

            return names.Count == count && (count == 0 || (names.Keys.Min() == 1 && names.Keys.Max() == count))
                ? [.. names.Values]
                : null;
        }
        catch (Exception e) when (e is TargetInvocationException or MemberAccessException or ArgumentException
            or InvalidCastException or AmbiguousMatchException or DecoderFallbackException)
        {
            return null;
        }
    }

    private static MethodInfo? FindMethod(Type? type, string name, Type[] parameters)
    {
        for (; type is not null; type = type.BaseType)
        {
            if (type.GetMethod(name, Any | BindingFlags.DeclaredOnly, null, parameters, null) is { IsAbstract: false } method)
            {
                return method;
            }
        }

        return null;
    }

    // isc_info_sql_select, isc_info_sql_describe_vars <count>, then for every column
    // isc_info_sql_sqlda_seq <number>, isc_info_sql_alias <name>, isc_info_sql_describe_end;
    // isc_info_end closes the answer, isc_info_truncated says that not everything fitted.
    internal static bool Parse(ReadOnlySpan<byte> answer, Encoding encoding, IDictionary<int, string> names, ref int count)
    {
        var pos = 0;
        var seq = 0;
        while (pos < answer.Length)
        {
            var item = answer[pos++];
            switch (item)
            {
                case InfoEnd:
                case InfoTruncated:
                    return true;
                case SqlSelect:
                case SqlDescribeEnd:
                    continue;
            }

            if (pos + 2 > answer.Length)
            {
                return false;
            }

            var length = answer[pos] | (answer[pos + 1] << 8);
            pos += 2;
            if (pos + length > answer.Length)
            {
                return false;
            }

            var value = answer.Slice(pos, length);
            pos += length;
            switch (item)
            {
                case SqlDescribeVars:
                    count = Number(value);
                    break;
                case SqlSqldaSeq:
                    seq = Number(value);
                    break;
                case SqlAlias when seq > 0:
                    names[seq] = encoding.GetString(value);
                    break;
                default:
                    return false;
            }
        }

        return true;
    }

    private static int Number(ReadOnlySpan<byte> value)
    {
        var number = 0;
        for (var i = value.Length - 1; i >= 0; i--)
        {
            number = (number << 8) | value[i];
        }

        return number;
    }

    /// <summary>The value cut to 32 bytes of UTF8 and 32 characters, on a character boundary; null if it already fits.</summary>
    internal static string? Fit(string value)
    {
        if (value.Length <= MaxBytes && Encoding.UTF8.GetByteCount(value) <= MaxBytes)
        {
            return null;
        }

        var length = 0;
        var bytes = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (bytes + rune.Utf8SequenceLength > MaxBytes || length + rune.Utf16SequenceLength > MaxBytes)
            {
                break;
            }

            bytes += rune.Utf8SequenceLength;
            length += rune.Utf16SequenceLength;
        }

        return value[..length];
    }
}
