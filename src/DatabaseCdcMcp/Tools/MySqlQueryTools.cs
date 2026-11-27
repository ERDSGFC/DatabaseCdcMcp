using System.ComponentModel;
using DatabaseCdcMcp.MySql;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using MySqlConnector;

namespace DatabaseCdcMcp.Tools;

[McpServerToolType]
public static class MySqlQueryTools
{
    [McpServerTool(
        Name = "get_mysql_tables",
        Title = "Get MySQL tables",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = true,
        UseStructuredContent = true)]
    [Description("Lists tables and views in a MySQL database. Use tableNamePrefix for a literal prefix or tableNameLike for a MySQL LIKE pattern such as %admin%. The two filters cannot be used together. This tool does not modify data.")]
    public static Task<MySqlTablesResponse> GetMysqlTables(
        MySqlQueryService queryService,
        [Description("Exact MySQL database name whose tables should be listed.")] string database,
        [Description("Optional literal table-name prefix. Characters such as underscore and percent are matched literally, not as SQL wildcards.")] string? tableNamePrefix = null,
        [Description("Maximum tables in this page. Must be between 1 and 1000; defaults to 100.")] int limit = 100,
        [Description("Number of tables to skip before this page. Use the previous response's nextOffset for pagination; defaults to 0.")] long offset = 0,
        [Description("Optional MySQL LIKE pattern for table names, such as %admin% to match names containing admin. Use this or tableNamePrefix, not both.")] string? tableNameLike = null,
        CancellationToken cancellationToken = default)
    {
        return InvokeAsync(() => queryService.GetTablesAsync(
            database,
            tableNamePrefix,
            limit,
            offset,
            tableNameLike,
            cancellationToken));
    }

    [McpServerTool(
        Name = "get_mysql_table_schema",
        Title = "Get MySQL table schema",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = true,
        UseStructuredContent = true)]
    [Description("Returns the column definitions and metadata for an existing MySQL table. Use this before interpreting row values when column names or types are unknown. This tool does not modify data.")]
    public static Task<MySqlTableSchemaResponse> GetMysqlTableSchema(
        MySqlQueryService queryService,
        [Description("Exact MySQL database name containing the table.")] string database,
        [Description("Exact MySQL table name whose column definitions should be returned.")] string table,
        CancellationToken cancellationToken = default)
    {
        return InvokeAsync(() => queryService.GetTableSchemaAsync(database, table, cancellationToken));
    }

    [McpServerTool(
        Name = "get_mysql_table_data",
        Title = "Get MySQL table data",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = true,
        UseStructuredContent = true)]
    [Description("Reads a paginated set of rows from an existing MySQL table. Use this for current table data or an initial snapshot; it does not read binlog history and does not modify data.")]
    public static Task<MySqlTableDataResponse> GetMysqlTableData(
        MySqlQueryService queryService,
        [Description("Exact MySQL database name containing the table.")] string database,
        [Description("Exact MySQL table name whose current rows should be returned.")] string table,
        [Description("Maximum rows in this page. Must be between 1 and 1000; defaults to 100.")] int limit = 100,
        [Description("Number of rows to skip before this page. Use the previous response's nextOffset for pagination; defaults to 0.")] long offset = 0,
        CancellationToken cancellationToken = default)
    {
        return InvokeAsync(() => queryService.GetTableDataAsync(database, table, limit, offset, cancellationToken));
    }

    [McpServerTool(
        Name = "execute_mysql_query",
        Title = "Execute read-only MySQL query",
        ReadOnly = true,
        Destructive = false,
        Idempotent = false,
        OpenWorld = true,
        UseStructuredContent = true)]
    [Description("Executes one read-only MySQL query and returns up to a limited number of rows. Supports SELECT, WITH ... SELECT, SHOW, DESCRIBE, DESC, and EXPLAIN. Set database to use unqualified table names in that schema; omit it when all tables are schema-qualified. Multiple statements, data-modifying clauses, locking clauses, executable comments, and sensitive file or advisory-lock functions are rejected. The configured MySQL user's database permissions still apply. This tool does not modify table data.")]
    public static Task<MySqlQueryResponse> ExecuteMysqlQuery(
        MySqlQueryService queryService,
        [Description("One read-only MySQL statement. A single trailing semicolon is allowed.")] string query,
        [Description("Optional exact MySQL database name used as the connection's default schema. When set, table names in query may be unqualified.")] string? database = null,
        [Description("Maximum rows in this result. Must be between 1 and 1000; defaults to 100.")] int limit = 100,
        [Description("Maximum execution time in seconds. Must be between 1 and 30; defaults to 30.")] int timeoutSeconds = 30,
        CancellationToken cancellationToken = default)
    {
        return InvokeAsync(() => queryService.ExecuteQueryAsync(query, database, limit, timeoutSeconds, cancellationToken));
    }

    private static async Task<T> InvokeAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (MySqlQueryException exception)
        {
            throw new McpException(exception.Message, exception);
        }
        catch (MySqlException exception)
        {
            throw new McpException("MySQL query failed. Check the database, table and configured user's permissions.", exception);
        }
    }
}
