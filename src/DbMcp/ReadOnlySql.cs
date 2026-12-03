namespace DbMcp;

internal static class ReadOnlySql
{
    // REPLACE is a string function: REPLACE INTO is already caught by INTO. NEXT is part of
    // FETCH NEXT pagination, so only the sequence form NEXT VALUE FOR is rejected (see Validate).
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

    public static string Validate(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql) || sql.Length > 65536)
            throw new UserFacingException("SQL must contain 1-65536 characters.");
        if (sql.Contains('\\'))
            throw new UserFacingException("Backslash escapes are not supported. Use bound @name or :name parameters.");

        string? first = null, previousWord = null;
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
                throw new UserFacingException("Only a single SELECT statement is allowed.");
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
                previousWord = null;
                continue;
            }
            if (char.IsLetter(character) || character == '_')
            {
                var start = index++;
                // After the first character '$' belongs to the identifier in every supported database
                // (Oracle V$SESSION); it never opens a PostgreSQL dollar quote there.
                while (index < sql.Length && (char.IsLetterOrDigit(sql[index]) || sql[index] is '_' or '$')) index++;
                var word = sql[start..index];
                first ??= word;
                if (index < sql.Length && sql[index] == '\'' &&
                    (word.Equals("q", StringComparison.OrdinalIgnoreCase) ||
                     word.Equals("nq", StringComparison.OrdinalIgnoreCase)))
                    throw new UserFacingException("Oracle alternative quoting is not supported. Use bound parameters.");
                if (Forbidden.Contains(word) || word.StartsWith("xp_", StringComparison.OrdinalIgnoreCase) ||
                    word.StartsWith("dblink", StringComparison.OrdinalIgnoreCase) ||
                    word.StartsWith("lo_", StringComparison.OrdinalIgnoreCase) ||
                    (word.Equals("VALUE", StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(previousWord, "NEXT", StringComparison.OrdinalIgnoreCase)))
                    throw new UserFacingException("Only read-only SELECT queries are allowed; a prohibited SQL token was found.");
                previousWord = word;
                continue;
            }
            if (character == '$')
                throw new UserFacingException("Dollar quoting and dollar parameters are not supported. Use bound @name or :name parameters.");
            previousWord = null;
            index++;
        }
        if (!string.Equals(first, "SELECT", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(first, "WITH", StringComparison.OrdinalIgnoreCase))
            throw new UserFacingException("Queries must start with SELECT or WITH.");
        return sql.Trim().TrimEnd(';');
    }
}
