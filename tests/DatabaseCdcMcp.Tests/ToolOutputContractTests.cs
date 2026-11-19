using System.Text.Json;
using DatabaseCdcMcp.Domain;
using DatabaseCdcMcp.MySql;
using DatabaseCdcMcp.Watches;
using ModelContextProtocol;
using Xunit;

namespace DatabaseCdcMcp.Tests;

public sealed class ToolOutputContractTests
{
    private static readonly DateTimeOffset Timestamp =
        new(2026, 11, 19, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TablesResponseKeepsNullFilters()
    {
        var response = new MySqlTablesResponse(
            "demo",
            null,
            null,
            [],
            0,
            100,
            0,
            false);

        using var document = Serialize(response);

        AssertNullProperty(document.RootElement, "tableNamePrefix");
        AssertNullProperty(document.RootElement, "tableNameLike");
    }

    [Fact]
    public void SchemaResponseKeepsNullDefaultValue()
    {
        var column = new MySqlColumnSchema(
            1,
            "update_user_id",
            "bigint",
            "bigint",
            "NO",
            string.Empty,
            null,
            string.Empty,
            string.Empty);
        var response = new MySqlTableSchemaResponse("demo", "organization_pad_config", [column]);

        using var document = Serialize(response);

        var responseColumns = document.RootElement.GetProperty("columns");
        AssertNullProperty(responseColumns[0], "defaultValue");
    }

    [Fact]
    public void WatchEventsKeepNullBeforeAndTransactionFields()
    {
        var change = new DatabaseChange(
            1,
            "watch:1",
            "demo",
            "organization_pad_config",
            ChangeOperation.Insert,
            null,
            new Dictionary<string, object?> { ["id"] = 1 },
            Timestamp,
            null,
            123,
            null,
            null);
        var transaction = new DatabaseTransaction(
            1,
            "mysql-bin.000001:123",
            null,
            Timestamp,
            "mysql-bin.000001",
            123,
            [],
            [change]);
        var response = new WatchEventsResponse("watch", "running", [transaction], 1, false);

        using var document = Serialize(response);

        var transactions = document.RootElement.GetProperty("transactions");
        AssertNullProperty(transactions[0], "gtid");

        var changes = transactions[0].GetProperty("changes");
        AssertNullProperty(changes[0], "before");
        AssertNullProperty(changes[0], "binlogFile");
        AssertNullProperty(changes[0], "gtid");
        AssertNullProperty(changes[0], "query");
    }

    [Fact]
    public void WatchStatusKeepsNullCompletionFields()
    {
        var response = new WatchStatusResponse(
            "watch",
            "running",
            0,
            0,
            Timestamp,
            Timestamp.AddMinutes(10),
            null,
            null,
            null);

        using var document = Serialize(response);

        AssertNullProperty(document.RootElement, "finishedAt");
        AssertNullProperty(document.RootElement, "finishReason");
        AssertNullProperty(document.RootElement, "error");
    }

    private static JsonDocument Serialize<T>(T value) =>
        JsonDocument.Parse(JsonSerializer.Serialize(value, McpJsonUtilities.DefaultOptions));

    private static void AssertNullProperty(JsonElement element, string propertyName)
    {
        Assert.True(element.TryGetProperty(propertyName, out var property), $"Missing {propertyName}.");
        Assert.Equal(JsonValueKind.Null, property.ValueKind);
    }
}
