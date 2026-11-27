using DatabaseCdcMcp.Configuration;
using DatabaseCdcMcp.MySql;
using Xunit;

namespace DatabaseCdcMcp.Tests;

public sealed class MySqlQueryServiceTests
{
    private readonly MySqlQueryService _service = new(
        new MySqlCdcSettings(string.Empty, 3306, string.Empty, string.Empty, 6_174));

    [Fact]
    public async Task InvalidLimitIsRejectedBeforeOpeningMySql()
    {
        var exception = await Assert.ThrowsAsync<MySqlQueryException>(() =>
            _service.GetTableDataAsync("demo", "orders", 0));

        Assert.Contains("limit must be between", exception.Message);
    }

    [Fact]
    public async Task NegativeOffsetIsRejectedBeforeOpeningMySql()
    {
        var exception = await Assert.ThrowsAsync<MySqlQueryException>(() =>
            _service.GetTableDataAsync("demo", "orders", 100, -1));

        Assert.Contains("offset must be zero or greater", exception.Message);
    }

    [Fact]
    public async Task MissingDatabaseIsRejectedBeforeOpeningMySql()
    {
        var exception = await Assert.ThrowsAsync<MySqlQueryException>(() =>
            _service.GetTableSchemaAsync(string.Empty, "orders"));

        Assert.Contains("database is required", exception.Message);
    }

    [Fact]
    public async Task InvalidTableListLimitIsRejectedBeforeOpeningMySql()
    {
        var exception = await Assert.ThrowsAsync<MySqlQueryException>(() =>
            _service.GetTablesAsync("demo", "sys_", limit: 1_001));

        Assert.Contains("limit must be between", exception.Message);
    }

    [Fact]
    public async Task NegativeTableListOffsetIsRejectedBeforeOpeningMySql()
    {
        var exception = await Assert.ThrowsAsync<MySqlQueryException>(() =>
            _service.GetTablesAsync("demo", "sys_", limit: 100, offset: -1));

        Assert.Contains("offset must be zero or greater", exception.Message);
    }

    [Fact]
    public async Task InvalidTableNamePrefixIsRejectedBeforeOpeningMySql()
    {
        var exception = await Assert.ThrowsAsync<MySqlQueryException>(() =>
            _service.GetTablesAsync("demo", new string('x', 65)));

        Assert.Contains("tableNamePrefix must be no longer", exception.Message);
    }

    [Fact]
    public async Task PrefixAndLikeFiltersCannotBeUsedTogether()
    {
        var exception = await Assert.ThrowsAsync<MySqlQueryException>(() =>
            _service.GetTablesAsync("demo", "sys_", tableNameLike: "%admin%"));

        Assert.Contains("cannot be used together", exception.Message);
    }

    [Fact]
    public async Task InvalidTableNameLikePatternIsRejectedBeforeOpeningMySql()
    {
        var exception = await Assert.ThrowsAsync<MySqlQueryException>(() =>
            _service.GetTablesAsync("demo", tableNameLike: new string('x', 257)));

        Assert.Contains("tableNameLike must be no longer", exception.Message);
    }

    [Fact]
    public async Task InvalidQueryLimitIsRejectedBeforeOpeningMySql()
    {
        var exception = await Assert.ThrowsAsync<MySqlQueryException>(() =>
            _service.ExecuteQueryAsync("SELECT 1", limit: 1_001));

        Assert.Contains("limit must be between", exception.Message);
    }

    [Fact]
    public async Task InvalidQueryTimeoutIsRejectedBeforeOpeningMySql()
    {
        var exception = await Assert.ThrowsAsync<MySqlQueryException>(() =>
            _service.ExecuteQueryAsync("SELECT 1", timeoutSeconds: 31));

        Assert.Contains("timeoutSeconds must be between", exception.Message);
    }

    [Fact]
    public async Task InvalidQueryDatabaseIsRejectedBeforeOpeningMySql()
    {
        var exception = await Assert.ThrowsAsync<MySqlQueryException>(() =>
            _service.ExecuteQueryAsync("SELECT 1", database: new string('x', 65)));

        Assert.Contains("database must be a valid MySQL identifier", exception.Message);
    }

    [Fact]
    public async Task EmptyQueryIsRejectedBeforeOpeningMySql()
    {
        var exception = await Assert.ThrowsAsync<MySqlQueryException>(() =>
            _service.ExecuteQueryAsync("   "));

        Assert.Contains("query is required", exception.Message);
    }

    [Fact]
    public async Task DataModifyingQueryIsRejectedBeforeOpeningMySql()
    {
        var exception = await Assert.ThrowsAsync<MySqlQueryException>(() =>
            _service.ExecuteQueryAsync("UPDATE orders SET status = 'paid'"));

        Assert.Contains("Only read-only MySQL queries are allowed", exception.Message);
    }

    [Fact]
    public async Task MultipleStatementsAreRejectedBeforeOpeningMySql()
    {
        var exception = await Assert.ThrowsAsync<MySqlQueryException>(() =>
            _service.ExecuteQueryAsync("SELECT 1; DELETE FROM orders"));

        Assert.Contains("exactly one read-only SQL statement", exception.Message);
    }

    [Fact]
    public async Task SelectIntoIsRejectedBeforeOpeningMySql()
    {
        var exception = await Assert.ThrowsAsync<MySqlQueryException>(() =>
            _service.ExecuteQueryAsync("SELECT * FROM orders INTO OUTFILE '/tmp/orders.txt'"));

        Assert.Contains("disallowed keyword 'INTO'", exception.Message);
    }

    [Fact]
    public async Task SelectShareLockIsRejectedBeforeOpeningMySql()
    {
        var exception = await Assert.ThrowsAsync<MySqlQueryException>(() =>
            _service.ExecuteQueryAsync("SELECT * FROM orders FOR SHARE"));

        Assert.Contains("locking clauses are not allowed", exception.Message);
    }

    [Fact]
    public async Task ExecutableCommentsAreRejectedBeforeOpeningMySql()
    {
        var exception = await Assert.ThrowsAsync<MySqlQueryException>(() =>
            _service.ExecuteQueryAsync("SELECT 1 /*!50000 ; DELETE FROM orders */"));

        Assert.Contains("executable comments are not allowed", exception.Message);
    }

    [Fact]
    public async Task FileAndAdvisoryLockFunctionsAreRejectedBeforeOpeningMySql()
    {
        var loadFileException = await Assert.ThrowsAsync<MySqlQueryException>(() =>
            _service.ExecuteQueryAsync("SELECT LOAD_FILE('/etc/passwd')"));
        var lockException = await Assert.ThrowsAsync<MySqlQueryException>(() =>
            _service.ExecuteQueryAsync("SELECT GET_LOCK('orders', 10)"));

        Assert.Contains("disallowed function 'LOAD_FILE'", loadFileException.Message);
        Assert.Contains("disallowed function 'GET_LOCK'", lockException.Message);
    }

    [Fact]
    public async Task SemicolonsInsideQuotedValuesAndCommentsAreAllowed()
    {
        var quotedValueException = await Assert.ThrowsAsync<MySqlQueryException>(() =>
            _service.ExecuteQueryAsync("SELECT 'one; two' AS value;"));
        var commentException = await Assert.ThrowsAsync<MySqlQueryException>(() =>
            _service.ExecuteQueryAsync("SELECT 1 /* ; is not a statement separator */"));

        Assert.Contains("MySQL is not configured", quotedValueException.Message);
        Assert.Contains("MySQL is not configured", commentException.Message);
    }

    [Fact]
    public async Task BackslashBeforeClosingQuoteIsDeferredToActualSqlMode()
    {
        var exception = await Assert.ThrowsAsync<MySqlQueryException>(() =>
            _service.ExecuteQueryAsync("SELECT 'C:\\'"));

        Assert.Contains("MySQL is not configured", exception.Message);
    }
}
