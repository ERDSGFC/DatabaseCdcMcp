using System.Text.Json;
using DatabaseCdcMcp.Configuration;
using DatabaseCdcMcp.Domain;
using DatabaseCdcMcp.MongoDb;
using DatabaseCdcMcp.Watches;
using ModelContextProtocol;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Serializers;
using MongoDB.Driver;
using Xunit;

namespace DatabaseCdcMcp.Tests;

public sealed class MongoChangeEventMappingTests
{
    private static readonly ObjectId DocumentId = ObjectId.GenerateNewId();

    [Fact]
    public void InsertEventIsMappedWithFullDocumentAndResumeToken()
    {
        var raw = new BsonDocument
        {
            ["_id"] = new BsonDocument("_data", "826B335FF6000000022B022C01"),
            ["operationType"] = "insert",
            ["clusterTime"] = new BsonTimestamp(1798529014, 2),
            ["wallTime"] = new BsonDateTime(DateTime.SpecifyKind(new DateTime(2026, 12, 29, 8, 0, 0), DateTimeKind.Utc)),
            ["ns"] = new BsonDocument { ["db"] = "demo", ["coll"] = "orders" },
            ["documentKey"] = new BsonDocument("_id", DocumentId),
            ["fullDocument"] = new BsonDocument
            {
                ["_id"] = DocumentId,
                ["name"] = "widget",
                ["price"] = new BsonDecimal128(12.5m),
                ["tags"] = new BsonArray(["a", "b"]),
                ["meta"] = new BsonDocument("source", "test")
            }
        };

        var mapped = MongoDbChangeStreamFactory.MapChange(
            new ChangeStreamDocument<BsonDocument>(raw, BsonDocumentSerializer.Instance));

        Assert.NotNull(mapped);
        Assert.Equal("demo", mapped.Database);
        Assert.Equal("orders", mapped.Collection);
        Assert.Equal(ChangeOperation.Insert, mapped.Operation);
        Assert.Equal("insert", mapped.OperationType);
        Assert.Equal("826B335FF6000000022B022C01", mapped.ResumeToken);
        Assert.Equal(new DateTimeOffset(2026, 12, 29, 8, 0, 0, TimeSpan.Zero), mapped.Timestamp);
        Assert.Equal(DocumentId.ToString(), mapped.FullDocument!["_id"]);
        Assert.Equal(12.5m, mapped.FullDocument["price"]);
        Assert.Equal(new object?[] { "a", "b" }, mapped.FullDocument["tags"]);
        Assert.Equal("test", ((IReadOnlyDictionary<string, object?>)mapped.FullDocument["meta"]!)["source"]);
        Assert.Null(mapped.UpdatedFields);
        Assert.Null(mapped.RemovedFields);
        Assert.Null(mapped.TransactionId);
    }

    [Fact]
    public void UpdateEventKeepsChangedFieldsAndTransactionId()
    {
        var raw = new BsonDocument
        {
            ["_id"] = new BsonDocument("_data", "token-2"),
            ["operationType"] = "update",
            ["clusterTime"] = new BsonTimestamp(1798529015, 1),
            ["ns"] = new BsonDocument { ["db"] = "demo", ["coll"] = "orders" },
            ["documentKey"] = new BsonDocument("_id", DocumentId),
            ["fullDocument"] = new BsonDocument { ["_id"] = DocumentId, ["status"] = "paid" },
            ["updateDescription"] = new BsonDocument
            {
                ["updatedFields"] = new BsonDocument("status", "paid"),
                ["removedFields"] = new BsonArray(["note"])
            },
            ["lsid"] = new BsonDocument("id", new BsonBinaryData(Guid.NewGuid(), GuidRepresentation.Standard)),
            ["txnNumber"] = new BsonInt64(7)
        };

        var mapped = MongoDbChangeStreamFactory.MapChange(
            new ChangeStreamDocument<BsonDocument>(raw, BsonDocumentSerializer.Instance));

        Assert.NotNull(mapped);
        Assert.Equal(ChangeOperation.Update, mapped.Operation);
        Assert.Equal("paid", mapped.UpdatedFields!["status"]);
        Assert.Equal(["note"], mapped.RemovedFields);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1798529015), mapped.Timestamp);
        Assert.StartsWith("token-2", mapped.ResumeToken);
        Assert.EndsWith(":7", mapped.TransactionId);
    }

    [Fact]
    public void ReplaceEventNormalizesToUpdateAndDeleteHasNoFullDocument()
    {
        var replaceRaw = new BsonDocument
        {
            ["_id"] = new BsonDocument("_data", "token-3"),
            ["operationType"] = "replace",
            ["ns"] = new BsonDocument { ["db"] = "demo", ["coll"] = "orders" },
            ["documentKey"] = new BsonDocument("_id", DocumentId),
            ["fullDocument"] = new BsonDocument("_id", DocumentId)
        };
        var deleteRaw = new BsonDocument
        {
            ["_id"] = new BsonDocument("_data", "token-4"),
            ["operationType"] = "delete",
            ["ns"] = new BsonDocument { ["db"] = "demo", ["coll"] = "orders" },
            ["documentKey"] = new BsonDocument("_id", DocumentId)
        };

        var replace = MongoDbChangeStreamFactory.MapChange(
            new ChangeStreamDocument<BsonDocument>(replaceRaw, BsonDocumentSerializer.Instance));
        var delete = MongoDbChangeStreamFactory.MapChange(
            new ChangeStreamDocument<BsonDocument>(deleteRaw, BsonDocumentSerializer.Instance));

        Assert.NotNull(replace);
        Assert.Equal(ChangeOperation.Update, replace.Operation);
        Assert.Equal("replace", replace.OperationType);
        Assert.NotNull(replace.FullDocument);

        Assert.NotNull(delete);
        Assert.Equal(ChangeOperation.Delete, delete.Operation);
        Assert.Null(delete.FullDocument);
        Assert.Equal(DocumentId.ToString(), delete.DocumentKey!["_id"]);
    }

    [Fact]
    public void UnsupportedOperationIsIgnored()
    {
        var raw = new BsonDocument
        {
            ["_id"] = new BsonDocument("_data", "token-5"),
            ["operationType"] = "drop",
            ["ns"] = new BsonDocument { ["db"] = "demo", ["coll"] = "orders" }
        };

        Assert.Null(MongoDbChangeStreamFactory.MapChange(
            new ChangeStreamDocument<BsonDocument>(raw, BsonDocumentSerializer.Instance)));
    }

    [Fact]
    public void MongoWatchEventsKeepNullFieldsOnTheWire()
    {
        var change = new MongoChangeEvent(
            1,
            "watch:1",
            "demo",
            "orders",
            ChangeOperation.Delete,
            "delete",
            new Dictionary<string, object?> { ["_id"] = "507f1f77bcf86cd799439011" },
            null,
            null,
            null,
            DateTimeOffset.UtcNow,
            "token",
            null);
        var response = new MongoWatchEventsResponse("watch", "running", [change], 1, false);

        using var document = JsonDocument.Parse(JsonSerializer.Serialize(response, McpJsonUtilities.DefaultOptions));
        var item = document.RootElement.GetProperty("changes")[0];

        Assert.Equal(JsonValueKind.Null, item.GetProperty("fullDocument").ValueKind);
        Assert.Equal(JsonValueKind.Null, item.GetProperty("updatedFields").ValueKind);
        Assert.Equal(JsonValueKind.Null, item.GetProperty("removedFields").ValueKind);
        Assert.Equal(JsonValueKind.Null, item.GetProperty("transactionId").ValueKind);
    }

    [Fact]
    public void MongoWatchStatusKeepsNullCompletionFields()
    {
        var response = new MongoWatchStatusResponse(
            "watch",
            "running",
            0,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddMinutes(10),
            null,
            null,
            null);

        using var document = JsonDocument.Parse(JsonSerializer.Serialize(response, McpJsonUtilities.DefaultOptions));

        Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("finishedAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("finishReason").ValueKind);
        Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("error").ValueKind);
    }

    [Fact]
    public async Task UnconfiguredFactoryFailsWithClearMessage()
    {
        var factory = new MongoDbChangeStreamFactory(new MongoDbCdcSettings(string.Empty, 100));

        var exception = await Assert.ThrowsAsync<MongoDbChangeStreamException>(
            () => factory.DetectDeploymentModeAsync(CancellationToken.None));

        Assert.Contains("MONGODB_CDC_URI", exception.Message);
    }
}
