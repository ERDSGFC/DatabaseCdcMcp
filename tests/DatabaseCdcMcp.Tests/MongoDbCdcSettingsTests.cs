using DatabaseCdcMcp.Configuration;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace DatabaseCdcMcp.Tests;

public sealed class MongoDbCdcSettingsTests
{
    [Fact]
    public void DefaultsAreAppliedWhenOnlyUriIsProvided()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MONGODB_CDC_URI"] = "mongodb://127.0.0.1:27017/?replicaSet=rs0"
            })
            .Build();

        var settings = MongoDbCdcSettings.FromConfiguration(configuration);

        Assert.True(settings.IsConfigured);
        Assert.Equal("mongodb://127.0.0.1:27017/?replicaSet=rs0", settings.Uri);
        Assert.Equal(MongoDbCdcSettings.DefaultMaxRetainedEvents, settings.MaxRetainedEvents);
    }

    [Fact]
    public void MissingUriLeavesSettingsUnconfigured()
    {
        var settings = MongoDbCdcSettings.FromConfiguration(new ConfigurationBuilder().Build());

        Assert.False(settings.IsConfigured);
        Assert.Equal(string.Empty, settings.Uri);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("not-a-number")]
    public void InvalidMaxRetainedEventsIsRejected(string value)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MONGODB_CDC_MAX_RETAINED_EVENTS"] = value
            })
            .Build();

        Assert.Throws<InvalidOperationException>(() => MongoDbCdcSettings.FromConfiguration(configuration));
    }

    [Fact]
    public void ValidMaxRetainedEventsIsParsed()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MONGODB_CDC_MAX_RETAINED_EVENTS"] = "4321"
            })
            .Build();

        Assert.Equal(4321, MongoDbCdcSettings.FromConfiguration(configuration).MaxRetainedEvents);
    }
}
