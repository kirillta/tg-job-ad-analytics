using System.Text.Json.Serialization;

namespace TgJobAdAnalytics.Models.Stacks;

[JsonConverter(typeof(JsonStringEnumConverter<AdSelectionMode>))]
public enum AdSelectionMode
{
    Tagged,
    JobChannel
}
