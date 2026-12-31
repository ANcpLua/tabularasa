using System.Globalization;

namespace Tabularasa.Data;

/// <summary>
/// Refuses SQL that is more than one SELECT. It first splits the text into words as the database does, because SQL Server
/// needs neither a semicolon nor a space before the next command: <c>SELECT 1.DELETE FROM t</c> is two statements.
/// </summary>
internal static class ReadOnlySql
{
    /// <summary>What writes inside a single statement: behind a WITH, or as SELECT ... INTO.</summary>
    private static readonly HashSet<string> s_writes = new(StringComparer.OrdinalIgnoreCase)
    {
        "INSERT", "UPDATE", "DELETE", "MERGE", "INTO",
    };

    /// <summary>
    /// The words that begin another statement on SQL Server. It reserves them, so a column with such a name has brackets
    /// there anyway. Only RECEIVE and CONVERSATION are not reserved, and both take messages out of a queue.
    /// The other databases need a semicolon before a second statement, and there a column may be called "open".
    /// </summary>
    internal static readonly IReadOnlySet<string> SqlServerCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "ADD", "ALTER", "BACKUP", "BEGIN", "BREAK", "CHECKPOINT", "CLOSE", "COMMIT", "CONTINUE", "CREATE", "DBCC",
        "DEALLOCATE", "DECLARE", "DENY", "DROP", "EXEC", "EXECUTE", "FETCH", "GOTO", "GRANT", "IF", "KILL", "LINENO",
        "OPEN", "PRINT", "RAISERROR", "READTEXT", "RECONFIGURE", "RESTORE", "RETURN", "REVERT", "REVOKE", "ROLLBACK",
        "SAVE", "SET", "SETUSER", "SHUTDOWN", "TRIGGER", "TRUNCATE", "UPDATETEXT", "USE", "WAITFOR", "WHILE",
        "WRITETEXT", "RECEIVE", "CONVERSATION",
    };

    private enum Kind
    {
        Word,
        Number,
        Quoted,
        Symbol,
    }

    public static void Ensure(string sql, SqlDialect dialect)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        var tokens = Split(sql, dialect);
        if (tokens.Count == 0 || !(tokens[0].Is("SELECT") || tokens[0].Is("WITH")))
        {
            throw new InvalidOperationException("Read-only queries must start with SELECT or WITH.");
        }

        var parenDepth = 0;
        var expectWithQuery = dialect == SqlDialect.SqlServer && tokens[0].Is("WITH");
        for (var i = 1; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Is(";") && i < tokens.Count - 1)
            {
                throw new InvalidOperationException("Read-only queries may contain only a single SQL statement.");
            }

            if (dialect == SqlDialect.SqlServer)
            {
                if (token.Is(":") && parenDepth == 0 && !IsDoubleColon(tokens, i)) // JSON_OBJECT('id':1) is none
                {
                    throw new InvalidOperationException("Read-only queries cannot contain a label ':'.");
                }

                if (parenDepth == 0 && token.Is("SELECT"))
                {
                    if (expectWithQuery && tokens[i - 1].Is(")"))
                    {
                        expectWithQuery = false;
                    }
                    else if (!IsAfterSetOperator(tokens, i))
                    {
                        throw new InvalidOperationException("Read-only queries may contain only a single SQL statement.");
                    }
                }
            }

            if (token.Is("("))
            {
                parenDepth++;
            }
            else if (token.Is(")") && parenDepth > 0)
            {
                parenDepth--;
            }

            if (IsCommand(tokens, i, dialect))
            {
                throw new InvalidOperationException($"Read-only queries cannot contain '{token.Text}'.");
            }
        }
    }

    private static bool IsDoubleColon(List<Token> tokens, int index)
    {
        var gluedPrev = tokens[index].Glued && tokens[index - 1].Is(":");
        var gluedNext = index + 1 < tokens.Count && tokens[index + 1].Glued && tokens[index + 1].Is(":");
        return gluedPrev != gluedNext;
    }

    private static bool IsAfterSetOperator(List<Token> tokens, int index)
    {
        var before = tokens[index - 1];
        return before.Is("UNION") || before.Is("INTERSECT") || before.Is("EXCEPT")
            || (before.Is("ALL") && index >= 2 && tokens[index - 2].Is("UNION"));
    }

    private static bool IsOffsetFetch(List<Token> tokens, int index)
    {
        if (index < 4 || !(tokens[index - 1].Is("ROWS") || tokens[index - 1].Is("ROW")))
        {
            return false;
        }

        var after = index + 1 < tokens.Count ? tokens[index + 1] : default;
        if (!after.Is("NEXT") && !after.Is("FIRST"))
        {
            return false;
        }

        var value = index + 2 < tokens.Count ? tokens[index + 2] : default;
        if (value.Is("FROM") || value.Is("GLOBAL") || value.Is("INTO"))
        {
            return false;
        }

        var depth = 0;
        for (var i = index - 2; i >= 0; i--)
        {
            if (tokens[i].Is(")"))
            {
                depth++;
            }
            else if (tokens[i].Is("("))
            {
                if (depth == 0)
                {
                    return false;
                }

                depth--;
            }
            else if (depth == 0 && tokens[i].Is("OFFSET"))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsCommand(List<Token> tokens, int index, SqlDialect dialect)
    {
        var token = tokens[index];
        var before = tokens[index - 1];
        var after = index + 1 < tokens.Count ? tokens[index + 1] : default;
        if (token.Kind != Kind.Word || IsName(tokens, index, dialect))
        {
            return false;
        }

        // How SQL Server is told to join, and other advice to its optimizer: INNER MERGE JOIN, OPTION (USE HINT (...)).
        if ((token.Is("MERGE") && (after.Is("JOIN") || after.Is("UNION")))
            || (token.Is("USE") && (before.Is("(") || before.Is(",")) && (after.Is("HINT") || after.Is("PLAN"))))
        {
            return false;
        }

        if (dialect != SqlDialect.SqlServer)
        {
            return s_writes.Contains(token.Text);
        }

        if (token.Is("FETCH") && IsOffsetFetch(tokens, index))
        {
            return false;
        }

        // NEXT VALUE FOR takes a number from a sequence, and it is gone. FETCH NEXT and a column "value" are fine.
        return s_writes.Contains(token.Text) || SqlServerCommands.Contains(token.Text)
            || (token.Is("VALUE") && before.Is("NEXT"));
    }

    /// <summary>
    /// t.set and @update are names. On SQL Server a colon ends a label, standalone `$` starts a money literal, and only
    /// a word, quoted name, or `)` before `.` qualifies a column or method (`$.DELETE` and `1..DELETE` do not).
    /// </summary>
    private static bool IsName(List<Token> tokens, int index, SqlDialect dialect)
    {
        var token = tokens[index];
        var before = tokens[index - 1];
        if (!token.Glued)
        {
            return false;
        }

        if (before.Is("@") || (before.Is(":") && dialect != SqlDialect.SqlServer))
        {
            return true;
        }

        if (before.Is("$"))
        {
            return dialect != SqlDialect.SqlServer;
        }

        if (before.Is("."))
        {
            return dialect != SqlDialect.SqlServer
                || (index >= 2 && (tokens[index - 2].Kind is Kind.Word or Kind.Quoted || tokens[index - 2].Is(")")));
        }

        return false;
    }

    private static List<Token> Split(string sql, SqlDialect dialect)
    {
        var tokens = new List<Token>();
        var glued = false;
        var i = 0;
        while (i < sql.Length)
        {
            var start = i;
            var c = sql[i];
            if (IsSpace(c, dialect))
            {
                i++;
                glued = false;
                continue;
            }

            if (StartsWith(sql, i, "--"))
            {
                var end = sql.AsSpan(i).IndexOfAny('\r', '\n');
                i = end < 0 ? sql.Length : i + end;
                glued = false;
                continue;
            }

            if (StartsWith(sql, i, "/*"))
            {
                i = EndOfComment(sql, i, nests: dialect != SqlDialect.Sqlite);
                glued = false;
                continue;
            }

            Kind kind;
            if (dialect == SqlDialect.PostgreSql && c == '$' && TryReadDollarQuote(sql, i, out var dollarEnd))
            {
                i = dollarEnd;
                kind = Kind.Quoted;
            }
            else if (c is '\'' or '"'
                || (c == '[' && dialect != SqlDialect.PostgreSql) // a[1] is an array in PostgreSQL
                || (c == '`' && dialect == SqlDialect.Sqlite))
            {
                var escapes = dialect == SqlDialect.PostgreSql && c == '\'' && glued && tokens[^1].Is("E"); // E'it\'s'
                i = EndOfQuote(sql, i, c == '[' ? ']' : c, escapes);
                kind = Kind.Quoted;
            }
            else if (IsNameStart(c, dialect))
            {
                i = dialect switch
                {
                    SqlDialect.PostgreSql => EndOf(sql, i, static ch => IsPostgreSqlNameStart(ch) || char.IsAsciiDigit(ch) || ch == '$'),
                    SqlDialect.SqlServer => EndOf(sql, i, static ch => char.IsLetterOrDigit(ch) || ch is '_' or '@' or '$' or '#'),
                    _ => EndOf(sql, i, static ch => char.IsLetterOrDigit(ch) || ch == '_'),
                };
                kind = Kind.Word;
            }
            else if (dialect == SqlDialect.SqlServer && TryReadSqlServerMoney(sql, i, out var moneyEnd))
            {
                i = moneyEnd;
                kind = Kind.Number;
            }
            else if (char.IsAsciiDigit(c))
            {
                i = ReadNumber(sql, i, dialect);
                kind = Kind.Number;
            }
            else
            {
                i++;
                kind = Kind.Symbol;
            }

            tokens.Add(new Token(kind, kind == Kind.Quoted ? "" : sql[start..i], glued));
            glued = true;
        }

        return tokens;
    }

    /// <summary>
    /// PostgreSQL knows only the six spaces of ASCII. Every other character beyond ASCII belongs to a name there, a
    /// no-break space and a euro sign too. SQL Server 2022 also separates tokens on ASCII control characters (0x00..0x20)
    /// and U+200B, so <c>NEXT\u0001VALUE</c> and <c>NEXT\u200BVALUE</c> read as two words there.
    /// </summary>
    private static bool IsSpace(char c, SqlDialect dialect) => dialect switch
    {
        SqlDialect.PostgreSql => c is ' ' or (>= '\t' and <= '\r'),
        SqlDialect.SqlServer => c is <= ' ' or '\u200B' || char.IsWhiteSpace(c),
        _ => char.IsWhiteSpace(c),
    };

    private static bool IsNameStart(char c, SqlDialect dialect) => dialect switch
    {
        SqlDialect.PostgreSql => IsPostgreSqlNameStart(c),
        SqlDialect.SqlServer => char.IsLetter(c) || c is '_' or '@' or '#',
        _ => char.IsLetter(c) || c == '_',
    };

    /// <summary>
    /// What a name or the tag of a dollar quote begins with in PostgreSQL. A name may go on with digits and $, so the $$ in
    /// <c>a$$</c> opens no quote.
    /// </summary>
    private static bool IsPostgreSqlNameStart(char c) => char.IsAsciiLetter(c) || c == '_' || c >= '\u0080';

    private static bool StartsWith(string sql, int index, string text) =>
        string.CompareOrdinal(sql, index, text, 0, text.Length) == 0;

    /// <summary>
    /// Reads a money literal the way SQL Server 2022 does: a currency symbol (<c>\p{Sc}</c>, or the backslash, which counts
    /// as one there), spaces and no other gap, a sign, digits, a dot, never an exponent. The sign needs no digit behind it:
    /// <c>$-</c> is 0.00, so <c>SELECT $--1 DELETE FROM t</c> holds no comment and deletes.
    /// </summary>
    private static bool TryReadSqlServerMoney(string sql, int start, out int end)
    {
        end = start;
        if (sql[start] != '\\' && char.GetUnicodeCategory(sql[start]) != UnicodeCategory.CurrencySymbol)
        {
            return false;
        }

        var i = EndOf(sql, start + 1, static c => c == ' ');
        if (i == sql.Length || !(sql[i] is '+' or '-' or '.' || char.IsAsciiDigit(sql[i])))
        {
            return false;
        }

        i = EndOf(sql, sql[i] is '+' or '-' ? i + 1 : i, char.IsAsciiDigit);
        end = i < sql.Length && sql[i] == '.' ? EndOf(sql, i + 1, char.IsAsciiDigit) : i;
        return true;
    }

    private static int ReadNumber(string sql, int start, SqlDialect dialect)
    {
        var i = start;
        if (sql[i] == '0' && i + 1 < sql.Length && sql[i + 1] is 'x' or 'X')
        {
            i = EndOf(sql, i + 2, char.IsAsciiHexDigit);
            while (dialect == SqlDialect.SqlServer && (StartsWith(sql, i, "\\\n") || StartsWith(sql, i, "\\\r\n")))
            {
                i = EndOf(sql, sql.IndexOf('\n', i) + 1, char.IsAsciiHexDigit); // a backslash carries it into the next line
            }

            return i;
        }

        i = EndOf(sql, i, char.IsAsciiDigit);
        if (i < sql.Length && sql[i] == '.')
        {
            i = EndOf(sql, i + 1, char.IsAsciiDigit);
        }

        if (i < sql.Length && sql[i] is 'e' or 'E')
        {
            var exponent = i + 1;
            if (exponent < sql.Length && sql[exponent] is '+' or '-')
            {
                if (exponent + 1 < sql.Length && char.IsAsciiDigit(sql[exponent + 1]))
                {
                    return EndOf(sql, exponent + 1, char.IsAsciiDigit);
                }

                // T-SQL treats bare `1e`, `1e-`, and `1e+` as float literals, so `SELECT 1e--1 DELETE t` has no comment.
                return dialect == SqlDialect.SqlServer ? exponent + 1 : i;
            }

            if (exponent < sql.Length && char.IsAsciiDigit(sql[exponent]))
            {
                return EndOf(sql, exponent, char.IsAsciiDigit);
            }

            if (dialect == SqlDialect.SqlServer)
            {
                return i + 1;
            }
        }

        return i;
    }

    /// <summary>
    /// Reads a PostgreSQL dollar-quoted string (<c>$$...$$</c> or <c>$tag$...$tag$</c>) following PostgreSQL's
    /// <c>dolq_start</c>/<c>dolq_cont</c> rules so positional parameters (<c>$1</c>) and bare <c>$name</c> stay untouched.
    /// </summary>
    private static bool TryReadDollarQuote(string sql, int start, out int end)
    {
        var next = start + 1;
        if (next >= sql.Length)
        {
            end = start;
            return false;
        }

        int delimiterEnd;
        if (sql[next] == '$')
        {
            delimiterEnd = next + 1;
        }
        else if (IsPostgreSqlNameStart(sql[next]))
        {
            var j = EndOf(sql, next, static c => IsPostgreSqlNameStart(c) || char.IsAsciiDigit(c));
            if (j >= sql.Length || sql[j] != '$')
            {
                end = start;
                return false;
            }

            delimiterEnd = j + 1;
        }
        else
        {
            end = start;
            return false;
        }

        var delimiter = sql.AsSpan(start, delimiterEnd - start);
        var closeOffset = sql.AsSpan(delimiterEnd).IndexOf(delimiter, StringComparison.Ordinal);
        if (closeOffset < 0)
        {
            throw new InvalidOperationException("Read-only queries must close every quote.");
        }

        end = delimiterEnd + closeOffset + delimiter.Length;
        return true;
    }

    private static int EndOf(string sql, int start, Func<char, bool> belongs)
    {
        var i = start;
        while (i < sql.Length && belongs(sql[i]))
        {
            i++;
        }

        return i;
    }

    private static int EndOfComment(string sql, int start, bool nests)
    {
        var depth = 1;
        for (var i = start + 2; i < sql.Length; i++)
        {
            if (StartsWith(sql, i, "*/"))
            {
                i++;
                if (--depth == 0)
                {
                    return i + 1;
                }
            }
            else if (nests && StartsWith(sql, i, "/*"))
            {
                i++;
                depth++;
            }
        }

        throw new InvalidOperationException("Read-only queries must close every comment.");
    }

    private static int EndOfQuote(string sql, int start, char quote, bool backslashEscapes)
    {
        for (var i = start + 1; i < sql.Length; i++)
        {
            if (backslashEscapes && sql[i] == '\\')
            {
                i++;
            }
            else if (sql[i] == quote)
            {
                if (i + 1 == sql.Length || sql[i + 1] != quote)
                {
                    return i + 1;
                }

                i++; // doubled, so it belongs to the text
            }
        }

        throw new InvalidOperationException("Read-only queries must close every quote.");
    }

    /// <param name="Kind">What it is.</param>
    /// <param name="Text">As it stands in the query; empty for quoted text, so that no value gets into a message.</param>
    /// <param name="Glued">Neither a space nor a comment stands between it and the token before.</param>
    private readonly record struct Token(Kind Kind, string Text, bool Glued)
    {
        public bool Is(string text) => string.Equals(Text, text, StringComparison.OrdinalIgnoreCase);
    }
}
