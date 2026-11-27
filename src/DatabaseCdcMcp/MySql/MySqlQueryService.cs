using System.ComponentModel;
using System.Data;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DatabaseCdcMcp.Configuration;
using MySqlConnector;

namespace DatabaseCdcMcp.MySql;

/// <summary>
/// Executes read-only queries against the configured MySQL server.
/// </summary>
public sealed class MySqlQueryService(MySqlCdcSettings settings)
{
    private const int MaxRowsPerPage = 1_000;
    private const int MaxIdentifierLength = 64;
    private const int MaxLikePatternLength = 256;
    private const int MaxQueryLength = 100_000;
    private const int MaxQueryTimeoutSeconds = 30;

    private static readonly HashSet<string> AllowedQueryStartKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT",
        "WITH",
        "SHOW",
        "DESCRIBE",
        "DESC",
        "EXPLAIN"
    };

    private static readonly Regex LeadingKeywordPattern = new(
        @"^\s*(?<keyword>[A-Za-z]+)\b",
        RegexOptions.CultureInvariant);

    private static readonly Regex ForbiddenKeywordPattern = new(
        @"\b(?:insert|update|delete|replace|merge|alter|create|drop|truncate|rename|grant|revoke|" +
        @"call|do|set|use|load|handler|lock|unlock|analyze|optimize|repair|flush|reset|kill|" +
        @"shutdown|install|uninstall|prepare|execute|deallocate|commit|rollback|savepoint|into)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ForbiddenFunctionPattern = new(
        @"\b(?:load_file|get_lock|release_lock|release_all_locks|sleep|benchmark)\s*\(",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ForbiddenShareLockPattern = new(
        @"\bfor\s+share\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Returns a page of tables and views in a database, optionally filtered by a literal name prefix.
    /// </summary>
    public async Task<MySqlTablesResponse> GetTablesAsync(
        string database,
        string? tableNamePrefix = null,
        int limit = 100,
        long offset = 0,
        string? tableNameLike = null,
        CancellationToken cancellationToken = default)
    {
        var normalizedDatabase = NormalizeIdentifier(database, "database");
        var normalizedPrefix = NormalizeTableNamePrefix(tableNamePrefix);
        var normalizedLike = NormalizeTableNameLike(tableNameLike);
        if (normalizedPrefix is not null && normalizedLike is not null)
        {
            throw new MySqlQueryException("tableNamePrefix and tableNameLike cannot be used together.");
        }

        ValidatePagination(limit, offset);

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        var tableFilter = normalizedPrefix is not null
            ? "AND LEFT(TABLE_NAME, CHAR_LENGTH(@tableNamePrefix)) = @tableNamePrefix"
            : normalizedLike is not null
                ? "AND TABLE_NAME LIKE @tableNameLike"
                : string.Empty;

        command.CommandText = $"""
            SELECT
                TABLE_NAME,
                TABLE_TYPE,
                ENGINE,
                TABLE_COMMENT
            FROM INFORMATION_SCHEMA.TABLES
            WHERE TABLE_SCHEMA = @database
              {tableFilter}
            ORDER BY TABLE_NAME
            LIMIT @limit OFFSET @offset
            """;
        command.Parameters.AddWithValue("@database", normalizedDatabase);
        if (normalizedPrefix is not null)
        {
            command.Parameters.AddWithValue("@tableNamePrefix", normalizedPrefix);
        }
        else if (normalizedLike is not null)
        {
            command.Parameters.AddWithValue("@tableNameLike", normalizedLike);
        }

        command.Parameters.Add("@limit", MySqlDbType.Int32).Value = limit + 1;
        command.Parameters.Add("@offset", MySqlDbType.Int64).Value = offset;

        var tables = new List<MySqlTableSummary>(limit);
        var hasMore = false;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (tables.Count == limit)
            {
                hasMore = true;
                break;
            }

            tables.Add(new MySqlTableSummary(
                reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetString(3)));
        }

        return new MySqlTablesResponse(
            normalizedDatabase,
            normalizedPrefix,
            normalizedLike,
            tables,
            offset,
            limit,
            checked(offset + tables.Count),
            hasMore);
    }

    /// <summary>
    /// Returns the column metadata for a table in ordinal order.
    /// </summary>
    public async Task<MySqlTableSchemaResponse> GetTableSchemaAsync(
        string database,
        string table,
        CancellationToken cancellationToken = default)
    {
        var normalizedDatabase = NormalizeIdentifier(database, "database");
        var normalizedTable = NormalizeIdentifier(table, "table");

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                ORDINAL_POSITION,
                COLUMN_NAME,
                DATA_TYPE,
                COLUMN_TYPE,
                IS_NULLABLE,
                COLUMN_KEY,
                COLUMN_DEFAULT,
                EXTRA,
                COLUMN_COMMENT
            FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = @database AND TABLE_NAME = @table
            ORDER BY ORDINAL_POSITION
            """;
        command.Parameters.AddWithValue("@database", normalizedDatabase);
        command.Parameters.AddWithValue("@table", normalizedTable);

        var columns = new List<MySqlColumnSchema>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            columns.Add(new MySqlColumnSchema(
                reader.GetInt32(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetValue(6),
                reader.GetString(7),
                reader.GetString(8)));
        }

        if (columns.Count == 0)
        {
            throw new MySqlQueryException(
                $"Table '{normalizedDatabase}.{normalizedTable}' does not exist or is not visible to the configured MySQL user.");
        }

        return new MySqlTableSchemaResponse(normalizedDatabase, normalizedTable, columns);
    }

    /// <summary>
    /// Returns a page of rows from a table. The extra row is used only to calculate HasMore.
    /// </summary>
    public async Task<MySqlTableDataResponse> GetTableDataAsync(
        string database,
        string table,
        int limit = 100,
        long offset = 0,
        CancellationToken cancellationToken = default)
    {
        var normalizedDatabase = NormalizeIdentifier(database, "database");
        var normalizedTable = NormalizeIdentifier(table, "table");
        ValidatePagination(limit, offset);

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT * FROM {QuoteIdentifier(normalizedDatabase)}.{QuoteIdentifier(normalizedTable)} LIMIT @limit OFFSET @offset";
        command.Parameters.Add("@limit", MySqlDbType.Int32).Value = limit + 1;
        command.Parameters.Add("@offset", MySqlDbType.Int64).Value = offset;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        var result = await ReadRowsAsync(reader, limit, cancellationToken);

        return new MySqlTableDataResponse(
            normalizedDatabase,
            normalizedTable,
            result.Columns,
            result.Rows,
            offset,
            limit,
            checked(offset + result.Rows.Count),
            result.HasMore);
    }

    /// <summary>
    /// Executes one validated read-only SQL statement inside a read-only transaction.
    /// SELECT and WITH queries are wrapped with an outer row limit; other supported
    /// statement types stop reading once the limit is reached.
    /// </summary>
    public async Task<MySqlQueryResponse> ExecuteQueryAsync(
        string query,
        string? database = null,
        int limit = 100,
        int timeoutSeconds = 30,
        CancellationToken cancellationToken = default)
    {
        var validatedQuery = ValidateReadOnlyQueryBeforeConnection(query);
        var normalizedDatabase = string.IsNullOrWhiteSpace(database)
            ? null
            : NormalizeIdentifier(database, "database");
        ValidatePagination(limit, 0);
        ValidateQueryTimeout(timeoutSeconds);

        await using var connection = await OpenConnectionAsync(cancellationToken, normalizedDatabase);
        await using var transaction = await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            isReadOnly: true,
            cancellationToken);

        var noBackslashEscapes = await UsesNoBackslashEscapesAsync(connection, transaction, cancellationToken);
        validatedQuery = ValidateReadOnlyQuery(validatedQuery.Query, !noBackslashEscapes);

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = timeoutSeconds;

        if (validatedQuery.UseDerivedTableLimit)
        {
            command.CommandText = $"""
                SELECT *
                FROM (
                {validatedQuery.Query}
                ) AS `cdc_query`
                LIMIT @cdc_query_limit
                """;
            command.Parameters.Add("@cdc_query_limit", MySqlDbType.Int32).Value = limit + 1;
        }
        else
        {
            command.CommandText = validatedQuery.Query;
        }

        MySqlQueryResponse response;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            var result = await ReadRowsAsync(
                reader,
                limit,
                cancellationToken,
                requireUniqueColumnNames: true);
            response = new MySqlQueryResponse(result.Columns, result.Rows, limit, result.HasMore);
        }

        await transaction.RollbackAsync(CancellationToken.None);
        return response;
    }

    private async Task<MySqlConnection> OpenConnectionAsync(
        CancellationToken cancellationToken,
        string? database = null)
    {
        if (!settings.IsConfigured)
        {
            throw new MySqlQueryException(
                "MySQL is not configured. Set MYSQL_CDC_HOST, MYSQL_CDC_USER and MYSQL_CDC_PASSWORD before querying the MCP server.");
        }

        var connectionStringBuilder = new MySqlConnectionStringBuilder
        {
            Server = settings.Hostname,
            Port = checked((uint)settings.Port),
            UserID = settings.Username,
            Password = settings.Password,
            SslMode = MySqlSslMode.None,
            ConnectionTimeout = 10,
            DefaultCommandTimeout = 30
        };
        if (database is not null)
        {
            connectionStringBuilder.Database = database;
        }

        try
        {
            var connection = new MySqlConnection(connectionStringBuilder.ConnectionString);
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch (Exception exception) when (exception is MySqlException or InvalidOperationException)
        {
            throw new MySqlQueryException("Unable to connect to MySQL.", exception);
        }
    }

    private static string NormalizeIdentifier(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new MySqlQueryException($"{parameterName} is required.");
        }

        var normalized = value.Trim();
        if (normalized.Length > MaxIdentifierLength || normalized.Contains('\0'))
        {
            throw new MySqlQueryException($"{parameterName} must be a valid MySQL identifier no longer than {MaxIdentifierLength} characters.");
        }

        return normalized;
    }

    private static string? NormalizeTableNamePrefix(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = value.Trim();
        if (normalized.Length > MaxIdentifierLength || normalized.Contains('\0'))
        {
            throw new MySqlQueryException(
                $"tableNamePrefix must be no longer than {MaxIdentifierLength} characters and cannot contain a null character.");
        }

        return normalized;
    }

    private static string? NormalizeTableNameLike(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = value.Trim();
        if (normalized.Length > MaxLikePatternLength || normalized.Contains('\0'))
        {
            throw new MySqlQueryException(
                $"tableNameLike must be no longer than {MaxLikePatternLength} characters and cannot contain a null character.");
        }

        return normalized;
    }

    private static void ValidatePagination(int limit, long offset)
    {
        if (limit is < 1 or > MaxRowsPerPage)
        {
            throw new MySqlQueryException($"limit must be between 1 and {MaxRowsPerPage}.");
        }

        if (offset < 0)
        {
            throw new MySqlQueryException("offset must be zero or greater.");
        }
    }

    private static void ValidateQueryTimeout(int timeoutSeconds)
    {
        if (timeoutSeconds is < 1 or > MaxQueryTimeoutSeconds)
        {
            throw new MySqlQueryException($"timeoutSeconds must be between 1 and {MaxQueryTimeoutSeconds}.");
        }
    }

    private static async Task<bool> UsesNoBackslashEscapesAsync(
        MySqlConnection connection,
        MySqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT @@SESSION.sql_mode";
        var sqlMode = await command.ExecuteScalarAsync(cancellationToken) as string;

        return sqlMode?.Split(',').Any(value =>
            string.Equals(value.Trim(), "NO_BACKSLASH_ESCAPES", StringComparison.OrdinalIgnoreCase)) == true;
    }

    private static ValidatedReadOnlyQuery ValidateReadOnlyQueryBeforeConnection(string query)
    {
        try
        {
            return ValidateReadOnlyQuery(query, backslashEscapes: true);
        }
        catch (MySqlQueryException defaultModeException)
        {
            try
            {
                // SQL mode can change how a backslash before a quote is interpreted.
                // A valid query for either interpretation is checked again against the
                // actual session mode after the connection is opened.
                return ValidateReadOnlyQuery(query, backslashEscapes: false);
            }
            catch (MySqlQueryException)
            {
                throw defaultModeException;
            }
        }
    }

    private static ValidatedReadOnlyQuery ValidateReadOnlyQuery(string query, bool backslashEscapes)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            throw new MySqlQueryException("query is required.");
        }

        if (query.Length > MaxQueryLength || query.Contains('\0'))
        {
            throw new MySqlQueryException(
                $"query must be no longer than {MaxQueryLength} characters and cannot contain a null character.");
        }

        var normalizedQuery = query.Trim();
        if (normalizedQuery.EndsWith(';'))
        {
            normalizedQuery = normalizedQuery[..^1].TrimEnd();
        }

        if (normalizedQuery.Length == 0)
        {
            throw new MySqlQueryException("query is required.");
        }

        var sanitizedQuery = SanitizeQuery(normalizedQuery, backslashEscapes);
        var keywordMatch = LeadingKeywordPattern.Match(sanitizedQuery);
        if (!keywordMatch.Success || !AllowedQueryStartKeywords.Contains(keywordMatch.Groups["keyword"].Value))
        {
            throw new MySqlQueryException(
                "Only read-only MySQL queries are allowed. query must start with SELECT, WITH, SHOW, DESCRIBE, DESC, or EXPLAIN.");
        }

        var forbiddenKeyword = ForbiddenKeywordPattern.Match(sanitizedQuery);
        if (forbiddenKeyword.Success)
        {
            throw new MySqlQueryException(
                $"query contains the disallowed keyword '{forbiddenKeyword.Value.ToUpperInvariant()}'.");
        }

        var forbiddenFunction = ForbiddenFunctionPattern.Match(sanitizedQuery);
        if (forbiddenFunction.Success)
        {
            throw new MySqlQueryException(
                $"query uses the disallowed function '{forbiddenFunction.Value.TrimEnd('(').Trim().ToUpperInvariant()}'.");
        }

        if (ForbiddenShareLockPattern.IsMatch(sanitizedQuery))
        {
            throw new MySqlQueryException("query locking clauses are not allowed.");
        }

        var keyword = keywordMatch.Groups["keyword"].Value;
        return new ValidatedReadOnlyQuery(
            normalizedQuery,
            string.Equals(keyword, "SELECT", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(keyword, "WITH", StringComparison.OrdinalIgnoreCase));
    }

    private static string SanitizeQuery(string query, bool backslashEscapes)
    {
        var sanitized = query.ToCharArray();
        var index = 0;
        while (index < query.Length)
        {
            var current = query[index];
            if (current is '\'' or '"' or '`')
            {
                index = SanitizeQuotedValue(query, sanitized, index, current, backslashEscapes);
                continue;
            }

            if (current == '#')
            {
                index = SanitizeLineComment(query, sanitized, index);
                continue;
            }

            if (current == '-' &&
                index + 1 < query.Length &&
                query[index + 1] == '-' &&
                (index + 2 == query.Length ||
                 IsMySqlCommentWhitespace(query[index + 2])))
            {
                index = SanitizeLineComment(query, sanitized, index);
                continue;
            }

            if (current == '/' && index + 1 < query.Length && query[index + 1] == '*')
            {
                var executableComment =
                    (index + 2 < query.Length && query[index + 2] == '!') ||
                    (index + 3 < query.Length &&
                     query[index + 2] is 'M' or 'm' &&
                     query[index + 3] == '!');
                if (executableComment)
                {
                    throw new MySqlQueryException("MySQL executable comments are not allowed in query.");
                }

                index = SanitizeBlockComment(query, sanitized, index);
                continue;
            }

            if (current == ';')
            {
                throw new MySqlQueryException("query must contain exactly one read-only SQL statement.");
            }

            index++;
        }

        return new string(sanitized);
    }

    private static bool IsMySqlCommentWhitespace(char value) =>
        value is ' ' or '\t' or '\r' or '\n' or '\f' or '\v';

    private static int SanitizeQuotedValue(
        string query,
        char[] sanitized,
        int startIndex,
        char quote,
        bool backslashEscapes)
    {
        sanitized[startIndex] = ' ';
        var index = startIndex + 1;
        while (index < query.Length)
        {
            if (backslashEscapes && quote != '`' && query[index] == '\\')
            {
                sanitized[index] = ' ';
                index++;
                if (index < query.Length)
                {
                    sanitized[index] = ' ';
                    index++;
                }

                continue;
            }

            if (query[index] == quote)
            {
                if (index + 1 < query.Length && query[index + 1] == quote)
                {
                    sanitized[index] = ' ';
                    sanitized[index + 1] = ' ';
                    index += 2;
                    continue;
                }

                sanitized[index] = ' ';
                return index + 1;
            }

            sanitized[index] = ' ';
            index++;
        }

        throw new MySqlQueryException("query contains an unterminated quoted value.");
    }

    private static int SanitizeLineComment(string query, char[] sanitized, int startIndex)
    {
        var index = startIndex;
        while (index < query.Length && query[index] != '\n')
        {
            sanitized[index] = ' ';
            index++;
        }

        return index;
    }

    private static int SanitizeBlockComment(string query, char[] sanitized, int startIndex)
    {
        var index = startIndex;
        while (index + 1 < query.Length)
        {
            if (query[index] == '*' && query[index + 1] == '/')
            {
                sanitized[index] = ' ';
                sanitized[index + 1] = ' ';
                return index + 2;
            }

            sanitized[index] = ' ';
            index++;
        }

        throw new MySqlQueryException("query contains an unterminated block comment.");
    }

    private static async Task<ReadRowsResult> ReadRowsAsync(
        MySqlDataReader reader,
        int limit,
        CancellationToken cancellationToken,
        bool requireUniqueColumnNames = false)
    {
        var columns = new List<string>(reader.FieldCount);
        for (var columnIndex = 0; columnIndex < reader.FieldCount; columnIndex++)
        {
            columns.Add(reader.GetName(columnIndex));
        }

        if (requireUniqueColumnNames)
        {
            var uniqueColumnNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var columnName in columns)
            {
                if (!uniqueColumnNames.Add(columnName))
                {
                    throw new MySqlQueryException(
                        $"query returned duplicate column name '{columnName}'. Use distinct aliases for duplicate columns.");
                }
            }
        }

        var rows = new List<IReadOnlyDictionary<string, object?>>(limit);
        var hasMore = false;
        while (await reader.ReadAsync(cancellationToken))
        {
            if (rows.Count == limit)
            {
                hasMore = true;
                break;
            }

            var row = new Dictionary<string, object?>(reader.FieldCount, StringComparer.OrdinalIgnoreCase);
            for (var columnIndex = 0; columnIndex < reader.FieldCount; columnIndex++)
            {
                row[columns[columnIndex]] = reader.IsDBNull(columnIndex) ? null : reader.GetValue(columnIndex);
            }

            rows.Add(row);
        }

        return new ReadRowsResult(columns, rows, hasMore);
    }

    private static string QuoteIdentifier(string identifier) => $"`{identifier.Replace("`", "``", StringComparison.Ordinal)}`";

    private readonly record struct ValidatedReadOnlyQuery(string Query, bool UseDerivedTableLimit);

    private readonly record struct ReadRowsResult(
        IReadOnlyList<string> Columns,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows,
        bool HasMore);
}

// MCP outputSchema marks nullable response properties as required, so keep them on the wire as null.
[Description("Metadata for one column in a MySQL table, in table ordinal order.")]
public sealed record MySqlColumnSchema(
    [property: Description("One-based position of the column in the table.")]
    int OrdinalPosition,
    [property: Description("Exact column name.")]
    string Name,
    [property: Description("Base MySQL data type, such as varchar, bigint, or datetime.")]
    string DataType,
    [property: Description("Complete MySQL column type declaration, including length, precision, unsigned, or enum values when applicable.")]
    string ColumnType,
    [property: Description("MySQL nullability marker: YES or NO.")]
    string IsNullable,
    [property: Description("MySQL index marker, such as PRI, UNI, MUL, or an empty string.")]
    string Key,
    [property: Description("Column default value reported by MySQL, or null when COLUMN_DEFAULT is null."),
        JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    object? DefaultValue,
    [property: Description("Additional MySQL column attributes, such as auto_increment or generated-column metadata.")]
    string Extra,
    [property: Description("Column comment stored in MySQL; an empty string means no comment.")]
    string Comment);

[Description("Column definitions for one existing MySQL table.")]
public sealed record MySqlTableSchemaResponse(
    [property: Description("Exact database name containing the table.")]
    string Database,
    [property: Description("Exact table name described by this response.")]
    string Table,
    [property: Description("Column definitions ordered by ordinalPosition.")]
    IReadOnlyList<MySqlColumnSchema> Columns);

[Description("Summary metadata for one MySQL table or view.")]
public sealed record MySqlTableSummary(
    [property: Description("Exact table or view name.")]
    string Name,
    [property: Description("MySQL table type, typically BASE TABLE or VIEW.")]
    string TableType,
    [property: Description("Storage engine name; null when MySQL does not report an engine, such as for a view."),
        JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    string? Engine,
    [property: Description("Table comment stored in MySQL; an empty string means no comment.")]
    string Comment);

[Description("A paginated list of tables and views in a MySQL database.")]
public sealed record MySqlTablesResponse(
    [property: Description("Exact database name queried.")]
    string Database,
    [property: Description("Literal table-name prefix applied to this query, or null when no prefix filter was used."),
        JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    string? TableNamePrefix,
    [property: Description("MySQL LIKE pattern applied to this query, or null when no pattern filter was used."),
        JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    string? TableNameLike,
    [property: Description("Tables and views in this page.")]
    IReadOnlyList<MySqlTableSummary> Tables,
    [property: Description("Number of matching tables skipped before this page.")]
    long Offset,
    [property: Description("Maximum number of tables requested for this page.")]
    int Limit,
    [property: Description("Offset to pass to the next request; meaningful when hasMore is true.")]
    long NextOffset,
    [property: Description("True when another page of matching tables is available.")]
    bool HasMore);

[Description("A paginated snapshot of current rows from one MySQL table.")]
public sealed record MySqlTableDataResponse(
    [property: Description("Exact database name containing the table.")]
    string Database,
    [property: Description("Exact table name queried.")]
    string Table,
    [property: Description("Column names in table result order.")]
    IReadOnlyList<string> Columns,
    [property: Description("Rows in this page; each object maps column names to their current database values.")]
    IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows,
    [property: Description("Number of rows skipped before this page.")]
    long Offset,
    [property: Description("Maximum number of rows requested for this page.")]
    int Limit,
    [property: Description("Offset to pass to the next request; meaningful when hasMore is true.")]
    long NextOffset,
    [property: Description("True when another page of rows is available.")]
    bool HasMore);

[Description("A limited snapshot of rows returned by one read-only MySQL query.")]
public sealed record MySqlQueryResponse(
    [property: Description("Column names in query result order.")]
    IReadOnlyList<string> Columns,
    [property: Description("Rows in this result; each object maps column names to their current database values.")]
    IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows,
    [property: Description("Maximum number of rows requested for this result.")]
    int Limit,
    [property: Description("True when the query produced more rows than the requested limit.")]
    bool HasMore);

public sealed class MySqlQueryException(string message, Exception? innerException = null)
    : Exception(message, innerException);
