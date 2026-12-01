using NSubstitute;
using OpenAI.Chat;
using System.ClientModel;
using TgJobAdAnalytics.Services.Uploads;

namespace Tests;

public class JobAdClassificationServiceTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReturnsClassification(bool isJobAd)
    {
        var client = Substitute.For<ChatClient>();
#pragma warning disable OPENAI001 // SDK model factory is used only to supply a test response.
        var completion = OpenAIChatModelFactory.ChatCompletion(
            content: new ChatMessageContent(ChatMessageContentPart.CreateTextPart(
                isJobAd ? "{\"isJobAd\":true}" : "{\"isJobAd\":false}")));
#pragma warning restore OPENAI001
        client.CompleteChatAsync(Arg.Any<IEnumerable<ChatMessage>>(),
                Arg.Any<ChatCompletionOptions>(), Arg.Any<CancellationToken>())
            .Returns(ClientResult.FromValue(completion,
                Substitute.For<System.ClientModel.Primitives.PipelineResponse>()));

        var service = new JobAdClassificationService(client);
        Assert.Equal(isJobAd, await service.IsJobAd("Post text", CancellationToken.None));
    }
}
