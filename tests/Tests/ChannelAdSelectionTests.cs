using TgJobAdAnalytics.Data.Messages;
using TgJobAdAnalytics.Models.Telegram.Enums;
using TgJobAdAnalytics.Services.Uploads;

namespace Tests;

public class ChannelAdSelectionTests
{
    [Theory]
    [InlineData("#vacancy", true)]
    [InlineData("#ВАКАНСИЯ", true)]
    [InlineData("#ищу", false)]
    [InlineData("#РЕЗЮМЕ", false)]
    public async Task KnownTagsSkipClassifier(string tag, bool expected)
    {
        var message = new MessageEntity { Tags = [tag], TextEntries = [new(TgTextEntryType.PlainText, "Post")] };
        Assert.Equal(expected, await TelegramAdPersistenceService.IsChannelAd(message,
            (_, _) => throw new InvalidOperationException("Classifier must not run"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task JobSeekerTagOverridesVacancyTag()
    {
        var message = new MessageEntity { Tags = ["#vacancy", "#РЕЗЮМЕ"] };
        Assert.False(await TelegramAdPersistenceService.IsChannelAd(message,
            (_, _) => throw new InvalidOperationException("Classifier must not run"), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnknownTagsUseClassifier(bool decision)
    {
        var message = new MessageEntity { Tags = ["#dotnet"], TextEntries = [new(TgTextEntryType.PlainText, "Post")] };
        var calls = 0;
        var result = await TelegramAdPersistenceService.IsChannelAd(message, (text, ct) =>
        {
            Assert.Equal("Post", text);
            Assert.Equal(TestContext.Current.CancellationToken, ct);
            calls++;
            return Task.FromResult(decision);
        }, TestContext.Current.CancellationToken);
        Assert.Equal(decision, result);
        Assert.Equal(1, calls);
    }
}
