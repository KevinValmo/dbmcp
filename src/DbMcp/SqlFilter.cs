namespace DbMcp;

/// <summary>
/// A conservative filter on the SQL of query (one SELECT or WITH) and of execute (one INSERT, UPDATE, DELETE or
/// MERGE). It is not a parser and not a security boundary: the database account's privileges are.
/// </summary>
internal static class SqlFilter
{
    // REPLACE is a string function: REPLACE INTO is already caught by INTO. NEXT is part of
    // FETCH NEXT pagination, so only the sequence form NEXT VALUE FOR is rejected (see IsForbidden).
    private static readonly HashSet<string> Forbidden = new(StringComparer.OrdinalIgnoreCase)
    {
        "INSERT", "UPDATE", "DELETE", "MERGE", "UPSERT", "INTO",
        "CREATE", "ALTER", "DROP", "TRUNCATE", "GRANT", "REVOKE", "DENY",
        "EXEC", "EXECUTE", "CALL", "DO", "BEGIN", "COMMIT", "ROLLBACK",
        "SAVEPOINT", "RELEASE", "SET", "RESET", "PRAGMA", "ATTACH", "DETACH",
        "VACUUM", "REINDEX", "ANALYZE", "COPY", "LOAD", "INSTALL",
        "OPENROWSET", "OPENQUERY", "OPENDATASOURCE", "BULK",
        "NEXTVAL", "SETVAL", "SET_CONFIG", "LOAD_EXTENSION", "WRITEFILE",
        "DBMS_LOCK", "DBMS_PIPE",
        // SQL Server runs "SELECT 1 KILL 52" as a batch: statements need no ';' there, so T-SQL
        // statements with side effects are rejected anywhere. Side-effect-free ones (DECLARE, USE,
        // OPEN/FETCH/CLOSE cursors) stay allowed because they are common column names.
        "WAITFOR", "KILL", "SHUTDOWN", "BACKUP", "RESTORE", "RECONFIGURE", "CHECKPOINT", "DBCC",
        "WRITETEXT", "UPDATETEXT", "SEND", "RECEIVE", "SETUSER", "ENABLE", "DISABLE"
    };

    private static readonly HashSet<string> Changes = new(StringComparer.OrdinalIgnoreCase)
    {
        "INSERT", "UPDATE", "DELETE", "MERGE"
    };

    // What a change needs and a query must not have: INSERT INTO and MERGE INTO, UPDATE ... SET, ON CONFLICT DO,
    // and sequence values for new keys (NEXTVAL, NEXT VALUE FOR). DDL and everything else stays forbidden.
    private static readonly HashSet<string> AllowedInChanges = new(StringComparer.OrdinalIgnoreCase)
    {
        "INTO", "SET", "DO", "NEXTVAL"
    };

    // The clauses that INTO can follow: INSERT INTO, MERGE INTO, OUTPUT ... INTO and RETURNING ... INTO
    // are part of a change, SELECT ... INTO is not.
    private static readonly HashSet<string> Clauses = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "INSERT", "MERGE", "OUTPUT", "RETURNING"
    };

    public static string ValidateQuery(string sql)
    {
        var words = Words(sql);
        var first = words.Find(word => word is not null);
        if (!Is(first, "SELECT") && !Is(first, "WITH"))
            throw new UserFacingException("Queries must start with SELECT or WITH.");
        for (var index = 0; index < words.Count; index++)
            if (IsForbidden(words, index))
                throw new UserFacingException("Only read-only SELECT queries are allowed; a prohibited SQL token was found.");
        return sql.Trim().TrimEnd(';');
    }

    public static string ValidateChange(string sql)
    {
        var words = Words(sql);
        var start = words.FindIndex(word => word is not null);
        var first = start < 0 ? null : words[start];
        if (first is null || !Changes.Contains(first) ||
            (Is(first, "UPDATE") && Is(words.Skip(start + 1).FirstOrDefault(), "STATISTICS")))
            throw new UserFacingException("execute runs one INSERT, UPDATE, DELETE or MERGE statement. Use query to read data.");
        var clause = first;
        for (var index = start + 1; index < words.Count; index++)
        {
            var word = words[index];
            if (word is null)
                continue;
            if (Clauses.Contains(word))
                clause = word;
            // SELECT ... INTO creates a table, and SQL Server runs it as a second statement of the batch.
            if (Is(word, "INTO") && Is(clause, "SELECT"))
                throw new UserFacingException("SELECT ... INTO creates a table: execute changes data only.");
            if (Changes.Contains(word))
            {
                // MERGE holds its own UPDATE, DELETE and INSERT actions; INSERT ... ON CONFLICT DO UPDATE an UPDATE.
                // Anything else would be a second statement, which SQL Server runs even without ';'.
                if ((Is(first, "MERGE") && !Is(word, "MERGE")) ||
                    (Is(first, "INSERT") && Is(word, "UPDATE") && Is(words[index - 1], "DO")))
                    continue;
                throw new UserFacingException("execute runs a single INSERT, UPDATE, DELETE or MERGE statement.");
            }
            if (!AllowedInChanges.Contains(word) && !IsNextValue(words, index) && IsForbidden(words, index))
                throw new UserFacingException(
                    "execute changes data only: DDL, procedures, transaction control and administrative commands are not allowed.");
        }
        return sql.Trim().TrimEnd(';');
    }

    /// <summary>The first keyword of a change that passed <see cref="ValidateChange"/>: INSERT, UPDATE, DELETE or MERGE.</summary>
    public static string ChangeStatement(string sql) => Words(sql).Find(word => word is not null)!.ToUpperInvariant();

    private static bool IsForbidden(List<string?> words, int index) => words[index] is { } word &&
        (Forbidden.Contains(word) || word.StartsWith("xp_", StringComparison.OrdinalIgnoreCase) ||
         word.StartsWith("dblink", StringComparison.OrdinalIgnoreCase) ||
         word.StartsWith("lo_", StringComparison.OrdinalIgnoreCase) ||
         IsNextValue(words, index));

    private static bool IsNextValue(List<string?> words, int index) =>
        index > 0 && Is(words[index], "VALUE") && Is(words[index - 1], "NEXT");

    private static bool Is(string? word, string keyword) => string.Equals(word, keyword, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The words of a single statement, outside strings, quoted identifiers and comments. A null stands for a
    /// string, an identifier in quotes or a symbol between two words; comments and white space leave no trace.
    /// </summary>
    private static List<string?> Words(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql) || sql.Length > 65536)
            throw new UserFacingException("SQL must contain 1-65536 characters.");
        if (sql.Contains('\\'))
            throw new UserFacingException("Backslash escapes are not supported. Use bound @name or :name parameters.");

        var words = new List<string?>();
        var terminated = false;
        for (var index = 0; index < sql.Length;)
        {
            var character = sql[index];
            if (char.IsWhiteSpace(character)) { index++; continue; }
            if (character == '-' && index + 1 < sql.Length && sql[index + 1] == '-')
            {
                while (index < sql.Length && sql[index] is not '\r' and not '\n') index++;
                continue;
            }
            if (character == '/' && index + 1 < sql.Length && sql[index + 1] == '*')
            {
                index += 2;
                var depth = 1;
                while (index < sql.Length && depth > 0)
                {
                    if (index + 1 < sql.Length && sql[index] == '/' && sql[index + 1] == '*')
                        throw new UserFacingException("Nested SQL comments are not supported.");
                    else if (index + 1 < sql.Length && sql[index] == '*' && sql[index + 1] == '/')
                    { depth--; index += 2; }
                    else index++;
                }
                if (depth != 0) throw new UserFacingException("Unterminated SQL comment.");
                continue;
            }
            if (terminated)
                throw new UserFacingException("Only a single SQL statement is allowed.");
            if (character == ';') { terminated = true; index++; continue; }
            if (character is '\'' or '"' or '[' or '`')
            {
                var closing = character == '[' ? ']' : character;
                var closed = false;
                index++;
                while (index < sql.Length)
                {
                    if (sql[index++] != closing) continue;
                    if (index < sql.Length && sql[index] == closing) { index++; continue; }
                    closed = true;
                    break;
                }
                if (!closed) throw new UserFacingException("Unterminated SQL string or identifier.");
                words.Add(null);
                continue;
            }
            if (char.IsLetter(character) || character == '_')
            {
                var start = index++;
                // After the first character '$' belongs to the identifier in every supported database
                // (Oracle V$SESSION); it never opens a PostgreSQL dollar quote there.
                while (index < sql.Length && (char.IsLetterOrDigit(sql[index]) || sql[index] is '_' or '$')) index++;
                var word = sql[start..index];
                if (index < sql.Length && sql[index] == '\'' && (Is(word, "q") || Is(word, "nq")))
                    throw new UserFacingException("Oracle alternative quoting is not supported. Use bound parameters.");
                words.Add(word);
                continue;
            }
            if (character == '$')
                throw new UserFacingException("Dollar quoting and dollar parameters are not supported. Use bound @name or :name parameters.");
            words.Add(null);
            index++;
        }
        return words;
    }
}
