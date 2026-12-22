using System.Text;

namespace CamusDB.WebConsole.Services;

/// <summary>
/// One statement of a script. <c>Text</c> is the trimmed statement without its <c>;</c>.
/// <c>Start</c> and <c>End</c> bound the raw piece in the script: <c>Start</c> is the first character
/// after the previous <c>;</c>, and <c>End</c> is the index of this statement's <c>;</c>, or the
/// script length for the last statement.
/// </summary>
public sealed record SqlStatement(string Text, int Start, int End);

/// <summary>What a statement that succeeded changes in the schema tree.</summary>
public enum SchemaEffect
{
    /// <summary>Nothing the tree shows: queries, DML, users, grants, extensions.</summary>
    None,

    /// <summary>
    /// The objects of the database the statement ran in: tables, views, indexes, sequences, functions,
    /// triggers, comments.
    /// </summary>
    Objects,

    /// <summary>The list of databases: CREATE, DROP, ALTER or RENAME DATABASE.</summary>
    Databases,
}

/// <summary>How CamusDB runs a statement inside an explicit transaction. See <see cref="SqlScript.TransactionScopeOf"/>.</summary>
public enum TransactionScope
{
    /// <summary>The statement is part of the transaction.</summary>
    Transaction,

    /// <summary>Schema DDL. The cluster setting <c>transactional_ddl_enabled</c> decides.</summary>
    SchemaDdl,

    /// <summary>
    /// <c>FLUSH PRIVILEGES</c>, <c>FLUSH SESSIONS</c>, <c>CANCEL QUERY</c>, <c>KILL TRANSACTION</c>, and a
    /// <c>GRANT</c> or <c>REVOKE</c> to a user on a function, a procedure or an extension. The server runs
    /// them at once, beside the transaction, and the transaction stays open.
    /// </summary>
    Immediate,

    /// <summary>
    /// A server-level statement that the server refuses inside an explicit transaction with
    /// <c>CADB0538</c>: database statements, <c>COMMENT ON DATABASE</c>, users, the other grants, and
    /// cluster settings. The refusal aborts the transaction on the server.
    /// </summary>
    Refused,
}

/// <summary>A statement that starts or ends the session's explicit transaction.</summary>
public enum TransactionStatement
{
    /// <summary>Any other statement.</summary>
    None,

    /// <summary><c>BEGIN</c> or <c>START TRANSACTION</c>.</summary>
    Begin,

    /// <summary><c>COMMIT</c>.</summary>
    Commit,

    /// <summary><c>ROLLBACK</c>.</summary>
    Rollback,

    /// <summary>
    /// A statement that starts with <c>BEGIN</c>, <c>START</c>, <c>COMMIT</c> or <c>ROLLBACK</c> but
    /// has more words than the server grammar accepts, such as <c>BEGIN ISOLATION LEVEL …</c> or
    /// <c>ROLLBACK TO SAVEPOINT …</c>.
    /// </summary>
    Unsupported,
}

/// <summary>
/// Reads SQL text the way the CamusDB lexer does, without a parser: it splits a script into its
/// statements and finds words outside strings, quoted names and comments.
///
/// <para>The rules copy the server's <c>SqlScriptSplitter</c>, which copies its lexer
/// (<c>SQLParser.Language.analyzer.lex</c>). Change them together:</para>
/// <list type="bullet">
/// <item><c>'…'</c> and <c>"…"</c> strings, where a doubled quote is a literal quote and a backslash is
/// an ordinary character;</item>
/// <item><c>E'…'</c> and <c>E"…"</c> strings, where a backslash also escapes the next character;</item>
/// <item><c>`…`</c> quoted identifiers;</item>
/// <item><c>-- …</c> comments to the end of the line, and <c>/* … */</c> comments, which do not nest;</item>
/// <item><c>$$ … $$</c> and <c>$tag$ … $tag$</c> dollar-quoted text, the C# body of <c>CREATE
/// FUNCTION</c> and <c>CREATE TRIGGER</c>. The text is raw up to the same quote, so it holds
/// semicolons, quotes and comments as text. The tag is an ASCII identifier.</item>
/// </list>
/// An unterminated quote, dollar quote or comment runs to the end of the text. The server reports
/// that error.
/// </summary>
public static class SqlScript
{
    internal enum TokenKind
    {
        Word,
        Parameter,
        String,
        QuotedIdentifier,
        Comment,
        Whitespace,
        Number,
        Symbol,
    }

    internal readonly record struct Token(TokenKind Kind, int Start, int End);

    /// <summary>
    /// Returns the statements of <paramref name="script"/> in order. A piece that holds only
    /// whitespace and comments is dropped, so a trailing <c>;</c> gives no empty statement.
    /// </summary>
    public static IReadOnlyList<SqlStatement> Split(string script)
    {
        ArgumentNullException.ThrowIfNull(script);

        List<SqlStatement> statements = [];
        int pieceStart = 0;
        bool hasCode = false;

        foreach (Token token in Tokenize(script))
        {
            if (token.Kind == TokenKind.Symbol && script[token.Start] == ';')
            {
                AddStatement(statements, script, pieceStart, token.Start, hasCode);
                pieceStart = token.End;
                hasCode = false;
                continue;
            }

            if (token.Kind is not (TokenKind.Whitespace or TokenKind.Comment))
                hasCode = true;
        }

        AddStatement(statements, script, pieceStart, script.Length, hasCode);
        return statements;
    }

    /// <summary>
    /// The statement that holds the character offset <paramref name="offset"/>, or null when the
    /// script has no statement. A cursor after the last statement gives the last statement. A cursor
    /// on the same line as a <c>;</c>, with only whitespace after it, gives the statement that the
    /// <c>;</c> ends, because that is the statement the user can see on that line.
    /// </summary>
    public static SqlStatement? StatementAt(string script, int offset)
    {
        IReadOnlyList<SqlStatement> statements = Split(script);
        if (statements.Count == 0)
            return null;

        offset = Math.Clamp(offset, 0, script.Length);

        for (int i = 0; i < statements.Count; i++)
        {
            SqlStatement statement = statements[i];
            if (offset > statement.End)
                continue;

            if (offset < statement.Start)
                return i > 0 ? statements[i - 1] : statement;

            if (i > 0 && statements[i - 1].End == statement.Start - 1 && IsBlankOnOneLine(script, statement.Start, offset))
                return statements[i - 1];

            return statement;
        }

        return statements[^1];
    }

    /// <summary>The first word of the statement, upper case, or an empty string.</summary>
    public static string FirstWord(string sql)
    {
        foreach (Token token in Tokenize(sql))
        {
            if (token.Kind is TokenKind.Whitespace or TokenKind.Comment)
                continue;

            return token.Kind == TokenKind.Word
                ? sql[token.Start..token.End].ToUpperInvariant()
                : "";
        }

        return "";
    }

    /// <summary>
    /// The statement that a leading <c>WITH</c> clause introduces: the text from its first keyword, such
    /// as <c>SELECT</c> in <c>WITH s AS (…) SELECT …</c> or <c>UPDATE</c> in <c>WITH s AS (…) UPDATE …</c>.
    /// For a statement with no <c>WITH</c> clause, the text from its first token. Leading white space and
    /// comments are skipped in both cases, so a prefix check sees the first keyword.
    ///
    /// <para>The server accepts a <c>WITH</c> in front of a <c>SELECT</c>, an <c>INSERT</c>, an
    /// <c>UPSERT</c>, an <c>UPDATE</c> and a <c>DELETE</c>, and it runs the statement after the clause.
    /// So the console chooses the reader, the paging and the message from that statement, as the
    /// driver (<c>CamusSqlSyntax.SkipLeadingWith</c>) chooses the endpoint. The clause has the form
    /// <c>WITH [RECURSIVE] name [(columns)] AS [[NOT] MATERIALIZED] (query) [, …]</c>. When the text does
    /// not have that form, the text from the <c>WITH</c> comes back, and the server reports the error.</para>
    /// </summary>
    public static string SkipLeadingWith(string sql)
    {
        List<Token> tokens = [];
        foreach (Token token in Tokenize(sql))
        {
            if (token.Kind is not (TokenKind.Whitespace or TokenKind.Comment))
                tokens.Add(token);
        }

        if (tokens.Count == 0)
            return "";

        string statement = sql[tokens[0].Start..];

        int i = 0;
        if (!IsWord(sql, tokens, i, "WITH"))
            return statement;
        i++;

        if (IsWord(sql, tokens, i, "RECURSIVE"))
            i++;

        while (true)
        {
            if (i >= tokens.Count || tokens[i].Kind is not (TokenKind.Word or TokenKind.QuotedIdentifier))
                return statement;
            i++;

            if (IsSymbol(sql, tokens, i, '('))
            {
                i = SkipParentheses(sql, tokens, i);
                if (i < 0)
                    return statement;
            }

            if (!IsWord(sql, tokens, i, "AS"))
                return statement;
            i++;

            if (IsWord(sql, tokens, i, "NOT"))
                i++;
            if (IsWord(sql, tokens, i, "MATERIALIZED"))
                i++;

            if (!IsSymbol(sql, tokens, i, '('))
                return statement;

            i = SkipParentheses(sql, tokens, i);
            if (i < 0 || i >= tokens.Count)
                return statement;

            if (!IsSymbol(sql, tokens, i, ','))
                return sql[tokens[i].Start..];
            i++;
        }

        static bool IsWord(string text, List<Token> list, int index, string word) =>
            index < list.Count
            && list[index].Kind == TokenKind.Word
            && text.AsSpan(list[index].Start, list[index].End - list[index].Start).Equals(word, StringComparison.OrdinalIgnoreCase);

        static bool IsSymbol(string text, List<Token> list, int index, char symbol) =>
            index < list.Count && list[index].Kind == TokenKind.Symbol && text[list[index].Start] == symbol;

        // The index after the ')' that closes the '(' at open, or -1 when the text ends first.
        static int SkipParentheses(string text, List<Token> list, int open)
        {
            int depth = 0;
            for (int j = open; j < list.Count; j++)
            {
                if (list[j].Kind != TokenKind.Symbol)
                    continue;

                char c = text[list[j].Start];
                if (c == '(')
                    depth++;
                else if (c == ')' && --depth == 0)
                    return j + 1;
            }

            return -1;
        }
    }

    /// <summary>
    /// What the statement changes in the schema tree when it succeeds. The second word separates a
    /// database from the objects in one, and from the users and extensions, which the tree does not
    /// show. TRUNCATE changes rows only.
    /// </summary>
    public static SchemaEffect SchemaEffectOf(string sql)
    {
        List<string> words = LeadingWords(sql, 2);
        if (words.Count == 0)
            return SchemaEffect.None;

        string second = words.Count > 1 ? words[1] : "";

        return words[0] switch
        {
            "CREATE" or "DROP" or "ALTER" or "RENAME" => second switch
            {
                "DATABASE" => SchemaEffect.Databases,
                "USER" or "EXTENSION" => SchemaEffect.None,
                _ => SchemaEffect.Objects,
            },
            "COMMENT" => SchemaEffect.Objects,
            "BEGIN" => second == "EDITION" ? SchemaEffect.Objects : SchemaEffect.None,
            _ => SchemaEffect.None,
        };
    }

    /// <summary>
    /// True for a statement that the editor confirms before it runs: <c>DROP TABLE</c>,
    /// <c>DROP DATABASE</c> and <c>TRUNCATE</c>. Each one removes rows, and no statement brings them
    /// back. The words can follow comments, and <c>IF EXISTS</c> comes after them, so the first two
    /// words decide.
    /// </summary>
    public static bool NeedsConfirmation(string sql)
    {
        List<string> words = LeadingWords(sql, 2);
        if (words.Count == 0)
            return false;

        return words[0] switch
        {
            "TRUNCATE" => true,
            "DROP" => words.Count > 1 && words[1] is "TABLE" or "DATABASE",
            _ => false,
        };
    }

    /// <summary>
    /// The transaction statement that <paramref name="sql"/> is. The server grammar accepts
    /// <c>BEGIN</c>, <c>START TRANSACTION</c>, <c>COMMIT</c> and <c>ROLLBACK</c> with nothing after them.
    /// The console runs these statements itself, because each REST request is a statement of its own
    /// and only the driver keeps a transaction open between them. Comments, and <c>;</c> at the end, can
    /// surround the words.
    /// </summary>
    public static TransactionStatement TransactionStatementOf(string sql)
    {
        List<Token> tokens = [];
        foreach (Token token in Tokenize(sql))
        {
            if (token.Kind is TokenKind.Whitespace or TokenKind.Comment)
                continue;

            tokens.Add(token);

            // Three tokens are enough to tell START TRANSACTION from a longer statement.
            if (tokens.Count > 3)
                break;
        }

        while (tokens.Count > 0 && tokens[^1].Kind == TokenKind.Symbol && sql[tokens[^1].Start] == ';')
            tokens.RemoveAt(tokens.Count - 1);

        if (tokens.Count == 0 || tokens[0].Kind != TokenKind.Word)
            return TransactionStatement.None;

        string first = Text(tokens[0]);
        bool alone = tokens.Count == 1;

        return first switch
        {
            // BEGIN EDITION 'v2' is a schema statement that starts an edition block inside the transaction.
            "BEGIN" => alone ? TransactionStatement.Begin
                : tokens[1].Kind == TokenKind.Word && Text(tokens[1]) == "EDITION" ? TransactionStatement.None
                : TransactionStatement.Unsupported,
            "START" => tokens.Count == 2 && tokens[1].Kind == TokenKind.Word && Text(tokens[1]) == "TRANSACTION"
                ? TransactionStatement.Begin
                : TransactionStatement.Unsupported,
            "COMMIT" => alone ? TransactionStatement.Commit : TransactionStatement.Unsupported,
            "ROLLBACK" => alone ? TransactionStatement.Rollback : TransactionStatement.Unsupported,
            _ => TransactionStatement.None,
        };

        string Text(Token token) => sql[token.Start..token.End].ToUpperInvariant();
    }

    /// <summary>
    /// True for <c>BEGIN EDITION 'name' [WITH (DEADLINE = '…')]</c>, which starts an edition block. It
    /// must be the first schema statement of an explicit transaction, and the <c>COMMIT</c> of the
    /// transaction publishes the new edition (the server's docs/schema-editions.md).
    /// </summary>
    public static bool IsBeginEdition(string sql)
    {
        List<string> words = LeadingWords(sql, 2);
        return words.Count == 2 && words[0] == "BEGIN" && words[1] == "EDITION";
    }

    /// <summary>
    /// How CamusDB runs <paramref name="sql"/> inside an explicit transaction.
    /// <list type="bullet">
    /// <item><see cref="TransactionScope.Refused"/>: the server-level statements of the server's
    /// <c>StatementScope.IsDatabaseScopedMutation</c> that commit at once in transactions of their own:
    /// <c>CREATE</c>, <c>DROP</c>, <c>ALTER</c> and <c>RENAME DATABASE</c>, <c>COMMENT ON DATABASE</c>,
    /// users, grants on tables and databases, and cluster settings. Inside an explicit transaction the
    /// server refuses them with <c>CADB0538</c>, and the refusal aborts the transaction
    /// (its <c>StatementScope.RefuseInOpenTransaction</c>).</item>
    /// <item><see cref="TransactionScope.Immediate"/>: <c>FLUSH PRIVILEGES</c>, <c>FLUSH SESSIONS</c>,
    /// <c>CANCEL QUERY</c> and <c>KILL TRANSACTION</c>, which run beside the transaction, and a
    /// <c>GRANT</c> or <c>REVOKE</c> to a user on a function, a procedure or an extension. Each one commits
    /// at once, and the transaction stays open.</item>
    /// <item><see cref="TransactionScope.SchemaDdl"/>: schema DDL. With the cluster setting
    /// <c>transactional_ddl_enabled</c> on (the default), the statement commits and rolls back with the
    /// transaction, or the server refuses it with <c>CADB0538</c>. With the setting off, the server
    /// commits each statement at once in an internal transaction of its own.</item>
    /// <item><see cref="TransactionScope.Transaction"/>: each other statement. A <c>GRANT</c> or
    /// <c>REVOKE</c> for <c>PUBLIC</c> on a function, a procedure or an extension is one of them: it
    /// changes the schema, and it commits and rolls back with the transaction.</item>
    /// </list>
    /// </summary>
    public static TransactionScope TransactionScopeOf(string sql)
    {
        List<string> words = LeadingWords(sql, 3);
        if (words.Count == 0)
            return TransactionScope.Transaction;

        string second = words.Count > 1 ? words[1] : "";
        string third = words.Count > 2 ? words[2] : "";

        return words[0] switch
        {
            "GRANT" or "REVOKE" => GrantScope(sql, words[0]),
            "CREATE" or "ALTER" or "DROP" => second is "USER" or "DATABASE" ? TransactionScope.Refused : TransactionScope.SchemaDdl,
            "COMMENT" => second == "ON" && third == "DATABASE" ? TransactionScope.Refused : TransactionScope.SchemaDdl,
            "RENAME" => second == "DATABASE" ? TransactionScope.Refused : TransactionScope.SchemaDdl,
            "TRUNCATE" => TransactionScope.SchemaDdl,
            "BEGIN" => second == "EDITION" ? TransactionScope.SchemaDdl : TransactionScope.Transaction,
            "SET" or "RESET" => second == "CLUSTER" && third == "SETTING"
                ? TransactionScope.Refused
                : TransactionScope.Transaction,
            "FLUSH" => second is "PRIVILEGES" or "SESSIONS" ? TransactionScope.Immediate : TransactionScope.Transaction,
            "CANCEL" => second == "QUERY" ? TransactionScope.Immediate : TransactionScope.Transaction,
            "KILL" => second == "TRANSACTION" ? TransactionScope.Immediate : TransactionScope.Transaction,
            _ => TransactionScope.Transaction,
        };
    }

    /// <summary>
    /// The name of a <see cref="TransactionScope.Refused"/> statement for a message, as the server's
    /// <c>CADB0538</c> refusal names it: <c>CREATE USER</c>, <c>DROP DATABASE</c>, <c>SET CLUSTER SETTING</c>.
    /// </summary>
    public static string ServerStatementName(string sql)
    {
        List<string> words = LeadingWords(sql, 3);
        string first = words.Count > 0 ? words[0] : "";
        string second = words.Count > 1 ? words[1] : "";

        return first switch
        {
            "GRANT" or "REVOKE" => first,
            "COMMENT" => "COMMENT ON DATABASE",
            "SET" or "RESET" => $"{first} CLUSTER SETTING",
            "ALTER" when second == "DATABASE" => "ALTER DATABASE",
            _ => $"{first} {second}",
        };
    }

    /// <summary>
    /// The scope of a <c>GRANT</c> or a <c>REVOKE</c>. Only one on a function, a procedure or an extension
    /// can run in an explicit transaction. For <c>PUBLIC</c> it is a schema change of the transaction; for
    /// a user it commits at once. Every other grant is refused. The object kind is the word after the
    /// first <c>ON</c>, and the grantee is the word after the last <c>TO</c> (grant) or <c>FROM</c>
    /// (revoke).
    /// </summary>
    private static TransactionScope GrantScope(string sql, string verb)
    {
        List<string> words = [];
        foreach (Token token in Tokenize(sql))
        {
            if (token.Kind == TokenKind.Word)
                words.Add(sql[token.Start..token.End].ToUpperInvariant());
        }

        int on = words.IndexOf("ON");
        if (on < 0 || on + 1 >= words.Count || words[on + 1] is not ("FUNCTION" or "PROCEDURE" or "EXTENSION"))
            return TransactionScope.Refused;

        int target = words.LastIndexOf(verb == "GRANT" ? "TO" : "FROM");
        bool forPublic = target > on && target + 1 < words.Count && words[target + 1] == "PUBLIC";

        return forPublic ? TransactionScope.Transaction : TransactionScope.Immediate;
    }

    /// <summary>The first words of the statement, upper case, up to the first token that is not a word.</summary>
    private static List<string> LeadingWords(string sql, int count)
    {
        List<string> words = [];
        foreach (Token token in Tokenize(sql))
        {
            if (token.Kind is TokenKind.Whitespace or TokenKind.Comment)
                continue;

            if (token.Kind != TokenKind.Word)
                break;

            words.Add(sql[token.Start..token.End].ToUpperInvariant());
            if (words.Count == count)
                break;
        }

        return words;
    }

    /// <summary>True when <paramref name="word"/> appears as a word anywhere in the statement.</summary>
    public static bool HasWord(string sql, string word) => FindWord(sql, word, topLevelOnly: false);

    /// <summary>True when <paramref name="word"/> appears as a word outside every parenthesis.</summary>
    public static bool HasTopLevelWord(string sql, string word) => FindWord(sql, word, topLevelOnly: true);

    /// <summary>
    /// True when the console can page through the statement: a single <c>SELECT</c> with no
    /// <c>LIMIT</c> or <c>OFFSET</c> of its own. The grammar puts <c>LIMIT</c> and <c>OFFSET</c> last
    /// in a <c>SELECT</c>, so the console can add them at the end. A set operation takes them at the
    /// end too, for the whole result.
    ///
    /// <para>The one exception is the row-locking clause, <c>FOR UPDATE …</c>, which comes after
    /// <c>LIMIT</c>. A top-level <c>FOR</c> in a <c>SELECT</c> can only start that clause, so such a
    /// statement is not paged.</para>
    ///
    /// <para>A <c>SELECT</c> after a <c>WITH</c> clause is paged too: the grammar takes <c>LIMIT</c> and
    /// <c>OFFSET</c> at the end of <c>WITH … SELECT …</c>. The queries of the clause are in
    /// parentheses, so their own <c>LIMIT</c> is not a top-level word.</para>
    /// </summary>
    public static bool IsPageableSelect(string sql)
    {
        string body = SkipLeadingWith(sql);
        if (FirstWord(body) != "SELECT")
            return false;

        if (Split(sql).Count != 1)
            return false;

        return !HasTopLevelWord(body, "LIMIT") && !HasTopLevelWord(body, "OFFSET") && !HasTopLevelWord(body, "FOR");
    }

    /// <summary>
    /// Adds <c>LIMIT</c> and <c>OFFSET</c> to a statement that <see cref="IsPageableSelect"/> accepts.
    /// The clauses go on a new line, so a <c>--</c> comment at the end of the statement cannot
    /// hide them.
    /// </summary>
    public static string WithPage(string sql, int limit, int offset)
    {
        string page = $"\nLIMIT {Math.Max(1, limit)}";
        if (offset > 0)
            page += $" OFFSET {offset}";

        return sql.TrimEnd() + page;
    }

    /// <summary>
    /// Replaces each string literal with <c>'********'</c> when the statement sets a password
    /// (<c>CREATE USER … IDENTIFIED BY '…'</c>, <c>ALTER USER … IDENTIFIED BY '…'</c>). Other
    /// statements come back unchanged. The query history stores the result, and the history must
    /// never keep a password.
    /// </summary>
    public static string RedactSecrets(string sql)
    {
        if (!HasWord(sql, "IDENTIFIED"))
            return sql;

        StringBuilder builder = new(sql.Length);
        int last = 0;

        foreach (Token token in Tokenize(sql))
        {
            if (token.Kind != TokenKind.String)
                continue;

            builder.Append(sql, last, token.Start - last).Append("'********'");
            last = token.End;
        }

        builder.Append(sql, last, sql.Length - last);
        return builder.ToString();
    }

    internal static IEnumerable<Token> Tokenize(string sql)
    {
        int i = 0;
        while (i < sql.Length)
        {
            char c = sql[i];
            int start = i;

            if (char.IsWhiteSpace(c))
            {
                while (i < sql.Length && char.IsWhiteSpace(sql[i]))
                    i++;
                yield return new Token(TokenKind.Whitespace, start, i);
                continue;
            }

            if (c == '-' && Next(sql, i) == '-')
            {
                int end = sql.IndexOf('\n', i);
                i = end < 0 ? sql.Length : end;
                yield return new Token(TokenKind.Comment, start, i);
                continue;
            }

            if (c == '/' && Next(sql, i) == '*')
            {
                int end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? sql.Length : end + 2;
                yield return new Token(TokenKind.Comment, start, i);
                continue;
            }

            if (c is '\'' or '"' or '`')
            {
                i = SkipQuoted(sql, i, backslashEscapes: false);
                yield return new Token(c == '`' ? TokenKind.QuotedIdentifier : TokenKind.String, start, i);
                continue;
            }

            if (c == '$' && DollarQuoteLength(sql, i) is int quoteLength and > 0)
            {
                // Raw text up to the same quote. With no closing quote, the rest of the text is in it.
                int close = sql.IndexOf(sql.Substring(i, quoteLength), i + quoteLength, StringComparison.Ordinal);
                i = close < 0 ? sql.Length : close + quoteLength;
                yield return new Token(TokenKind.String, start, i);
                continue;
            }

            if (char.IsAsciiLetter(c) || c == '_')
            {
                i++;
                while (i < sql.Length && (char.IsAsciiLetterOrDigit(sql[i]) || sql[i] == '_'))
                    i++;

                // E'…' and E"…": the E has to be a whole token, so name'x' is not an escape string.
                if (i - start == 1 && c is 'E' or 'e' && i < sql.Length && sql[i] is '\'' or '"')
                {
                    i = SkipQuoted(sql, i, backslashEscapes: true);
                    yield return new Token(TokenKind.String, start, i);
                    continue;
                }

                yield return new Token(TokenKind.Word, start, i);
                continue;
            }

            if (c == '@' && i + 1 < sql.Length && (char.IsAsciiLetter(sql[i + 1]) || sql[i + 1] == '_'))
            {
                i += 2;
                while (i < sql.Length && (char.IsAsciiLetterOrDigit(sql[i]) || sql[i] == '_'))
                    i++;
                yield return new Token(TokenKind.Parameter, start, i);
                continue;
            }

            if (char.IsAsciiDigit(c))
            {
                // 1E5 and 1_000 are one number, and 1E'x' is a number and a plain string.
                while (i < sql.Length && (char.IsAsciiLetterOrDigit(sql[i]) || sql[i] is '_' or '.'))
                    i++;
                yield return new Token(TokenKind.Number, start, i);
                continue;
            }

            i++;
            yield return new Token(TokenKind.Symbol, start, i);
        }
    }

    private static bool FindWord(string sql, string word, bool topLevelOnly)
    {
        int depth = 0;
        foreach (Token token in Tokenize(sql))
        {
            if (token.Kind == TokenKind.Symbol)
            {
                char c = sql[token.Start];
                if (c == '(')
                    depth++;
                else if (c == ')' && depth > 0)
                    depth--;
                continue;
            }

            if (token.Kind != TokenKind.Word || (topLevelOnly && depth > 0))
                continue;

            if (sql.AsSpan(token.Start, token.End - token.Start).Equals(word, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Steps past a quoted run that opens at <paramref name="start"/>. A doubled quote stays inside a
    /// string. A backslash escapes the next character only in an <c>E'…'</c> string.
    /// </summary>
    private static int SkipQuoted(string sql, int start, bool backslashEscapes)
    {
        char quote = sql[start];
        int i = start + 1;
        while (i < sql.Length)
        {
            char c = sql[i];

            if (backslashEscapes && c == '\\')
            {
                i += 2;
                continue;
            }

            if (c == quote)
            {
                if (quote != '`' && Next(sql, i) == quote)
                {
                    i += 2;
                    continue;
                }

                return i + 1;
            }

            i++;
        }

        return sql.Length;
    }

    /// <summary>
    /// The length of the dollar quote that starts at <paramref name="start"/>: <c>$$</c>, or <c>$</c>,
    /// an ASCII identifier and <c>$</c>. Zero when the <c>$</c> there starts no quote.
    /// </summary>
    private static int DollarQuoteLength(string sql, int start)
    {
        int i = start + 1;

        if (i < sql.Length && (char.IsAsciiLetter(sql[i]) || sql[i] == '_'))
        {
            while (i < sql.Length && (char.IsAsciiLetterOrDigit(sql[i]) || sql[i] == '_'))
                i++;
        }

        return i < sql.Length && sql[i] == '$' ? i + 1 - start : 0;
    }

    private static char Next(string sql, int i) => i + 1 < sql.Length ? sql[i + 1] : '\0';

    private static bool IsBlankOnOneLine(string script, int start, int end)
    {
        for (int i = start; i < end; i++)
        {
            if (script[i] == '\n' || !char.IsWhiteSpace(script[i]))
                return false;
        }

        return true;
    }

    private static void AddStatement(List<SqlStatement> statements, string script, int start, int end, bool hasCode)
    {
        if (hasCode)
            statements.Add(new SqlStatement(script[start..end].Trim(), start, end));
    }
}
