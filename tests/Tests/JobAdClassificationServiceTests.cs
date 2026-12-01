using NSubstitute;
using OpenAI.Chat;
using System.ClientModel;
using TgJobAdAnalytics.Services.Uploads;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using TgJobAdAnalytics.Migrations;
using Microsoft.Extensions.Options;
using TgJobAdAnalytics.Data;
using TgJobAdAnalytics.Models.OpenAI;
using TgJobAdAnalytics.Models.Uploads;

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

        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        var factory = Substitute.For<IDbContextFactory<ApplicationDbContext>>();
        factory.CreateDbContextAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(new ApplicationDbContext(options)));
        await using (var context = new ApplicationDbContext(options))
        {
            Assert.False(context.Database.HasPendingModelChanges());
            var migration = new CacheJobAdClassifications { ActiveProvider = "Microsoft.EntityFrameworkCore.Sqlite" };
            var commands = context.GetService<IMigrationsSqlGenerator>().Generate(migration.UpOperations);
            foreach (var command in commands)
                await context.Database.ExecuteSqlRawAsync(command.CommandText, TestContext.Current.CancellationToken);
        }

        using var service = new JobAdClassificationService(client, factory,
            Options.Create(new UploadOptions()), Options.Create(new OpenAiOptions { Model = "test-model" }));
        Assert.Equal(isJobAd, await service.IsJobAd("Post text", CancellationToken.None));
        Assert.Equal(isJobAd, await service.IsJobAd("Post text", CancellationToken.None));
        await client.Received(1).CompleteChatAsync(Arg.Any<IEnumerable<ChatMessage>>(),
            Arg.Any<ChatCompletionOptions>(), Arg.Any<CancellationToken>());

        Assert.Equal(isJobAd, await service.IsJobAd("Changed text", CancellationToken.None));
        await client.Received(2).CompleteChatAsync(Arg.Any<IEnumerable<ChatMessage>>(),
            Arg.Any<ChatCompletionOptions>(), Arg.Any<CancellationToken>());

        using var retryService = new JobAdClassificationService(client, factory,
            Options.Create(new UploadOptions { RetryJobAdClassification = true }), Options.Create(new OpenAiOptions { Model = "test-model" }));
        Assert.Equal(isJobAd, await retryService.IsJobAd("Post text", CancellationToken.None));
        await client.Received(3).CompleteChatAsync(Arg.Any<IEnumerable<ChatMessage>>(),
            Arg.Any<ChatCompletionOptions>(), Arg.Any<CancellationToken>());

        client.CompleteChatAsync(Arg.Any<IEnumerable<ChatMessage>>(),
                Arg.Any<ChatCompletionOptions>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<ClientResult<ChatCompletion>>(new InvalidOperationException("API unavailable")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.IsJobAd("Failed post", CancellationToken.None));
        await using (var context = new ApplicationDbContext(options))
            Assert.Equal(2, await context.JobAdClassifications.CountAsync(TestContext.Current.CancellationToken));

        client.CompleteChatAsync(Arg.Any<IEnumerable<ChatMessage>>(),
                Arg.Any<ChatCompletionOptions>(), Arg.Any<CancellationToken>())
            .Returns(ClientResult.FromValue(completion,
                Substitute.For<System.ClientModel.Primitives.PipelineResponse>()));
        Assert.Equal(isJobAd, await service.IsJobAd("Failed post", CancellationToken.None));

        client.ClearReceivedCalls();
        using var otherModelService = new JobAdClassificationService(client, factory,
            Options.Create(new UploadOptions()), Options.Create(new OpenAiOptions { Model = "other-model" }));
        Assert.Equal(isJobAd, await otherModelService.IsJobAd("Post text", CancellationToken.None));
        await client.Received(1).CompleteChatAsync(Arg.Any<IEnumerable<ChatMessage>>(),
            Arg.Any<ChatCompletionOptions>(), Arg.Any<CancellationToken>());
    }
}
