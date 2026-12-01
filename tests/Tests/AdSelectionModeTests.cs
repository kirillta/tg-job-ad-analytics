using System.Text.Json;
using TgJobAdAnalytics.Models.Stacks;

namespace Tests;

public class AdSelectionModeTests
{
    [Theory]
    [InlineData("{}", AdSelectionMode.Tagged)]
    [InlineData("{\"adSelectionMode\":\"Tagged\"}", AdSelectionMode.Tagged)]
    [InlineData("{\"adSelectionMode\":\"JobChannel\"}", AdSelectionMode.JobChannel)]
    public void ReadsSelectionMode(string json, AdSelectionMode expected)
    {
        var entry = JsonSerializer.Deserialize<ChannelStackEntry>(json)!;
        Assert.Equal(expected, entry.AdSelectionMode);
    }

    [Fact]
    public void RejectsUnknownMode()
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ChannelStackEntry>(
            "{\"adSelectionMode\":\"JobChanel\"}"));
    }
}
