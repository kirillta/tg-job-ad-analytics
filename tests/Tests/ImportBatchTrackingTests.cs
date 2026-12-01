using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using TgJobAdAnalytics.Data;
using TgJobAdAnalytics.Models.Messages;
using TgJobAdAnalytics.Models.OpenAI;
using TgJobAdAnalytics.Models.Stacks;
using TgJobAdAnalytics.Models.Telegram;
using TgJobAdAnalytics.Models.Telegram.Enums;
using TgJobAdAnalytics.Models.Uploads;
using TgJobAdAnalytics.Models.Uploads.Enums;
using TgJobAdAnalytics.Models.Vectors;
using TgJobAdAnalytics.Services.Stacks;
using TgJobAdAnalytics.Services.Uploads;
using TgJobAdAnalytics.Services.Vectors;

namespace Tests;

public class ImportBatchTrackingTests
{
    [Theory]
    [InlineData(UploadedDataState.New, AdSelectionMode.Tagged)]
    [InlineData(UploadedDataState.Existing, AdSelectionMode.Tagged)]
    [InlineData(UploadedDataState.New, AdSelectionMode.JobChannel)]
    [InlineData(UploadedDataState.Existing, AdSelectionMode.JobChannel)]
    public async Task ImportClearsCommittedBatchesAndSupportsAppend(UploadedDataState initialAdState, AdSelectionMode selectionMode)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        var observer = new BatchObserver();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
            .AddInterceptors(observer).Options;
        await using var context = new ApplicationDbContext(options);
        await context.Database.EnsureCreatedAsync(ct);
        var factory = Substitute.For<IDbContextFactory<ApplicationDbContext>>();
        factory.CreateDbContextAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(new ApplicationDbContext(options)));

        var mappingPath = Path.GetTempFileName();
        var exportPath = Path.GetTempFileName();
        var sourcePath = Path.Combine(Path.GetTempPath(), $"sources-{Guid.NewGuid():N}");
        try
        {
            await File.WriteAllTextAsync(mappingPath,
                System.Text.Json.JsonSerializer.Serialize(new ChannelStackMapping
                {
                    Channels = [new ChannelStackEntry { ChatId = 42, Channel = "Test", StackName = "dotnet", AdSelectionMode = selectionMode }]
                }), ct);
            var mapping = new ChannelStackMappingManager(NullLogger<ChannelStackMappingManager>.Instance,
                factory, Options.Create(new StackMappingOptions { MappingFilePath = mappingPath }));
            await mapping.Update();
            observer.BatchCounts.Clear();

            var upload = Options.Create(new UploadOptions { BatchSize = 2 });
            var parallel = Options.Create(new ParallelOptions { MaxDegreeOfParallelism = 1 });
            var config = new OptionVectorizationConfig(Options.Create(new VectorizationOptions()));
            var messages = new TelegramMessagePersistenceService(NullLogger<TelegramMessagePersistenceService>.Instance,
                context, upload, parallel, mapping);
            using var classifier = new JobAdClassificationService(Substitute.For<OpenAI.Chat.ChatClient>(), factory,
                upload, Options.Create(new OpenAiOptions { Model = "test-model" }));
            var ads = new TelegramAdPersistenceService(NullLogger<TelegramAdPersistenceService>.Instance,
                context, parallel, upload, new MinHashVectorizer(config), new VectorStore(context, config),
                new VectorIndex(context, config), new ChannelStackResolverFactory(NullLoggerFactory.Instance, context, mapping),
                mapping, classifier);
            var chat = new TgChat(42, "Test", Enumerable.Range(1, 5).Select(id => new TgMessage(id, DateTime.UtcNow,
                [new TgTextEntry(new string('a', 350), TgTextEntryType.PlainText),
                 new TgTextEntry("#vacancy", TgTextEntryType.HashTag)])).ToList());

            await File.WriteAllTextAsync(exportPath, System.Text.Json.JsonSerializer.Serialize(chat), ct);
            var metadata = await TelegramChatJsonReader.ReadMetadata(exportPath, ct);
            var imported = 0;
            await using (var input = new TelegramChatJsonReader(exportPath))
            {
                await foreach (var batch in input.ReadBatches(upload.Value.BatchSize, ct))
                    imported += await messages.Upsert(metadata with { Messages = batch }, UploadedDataState.New, DateTime.UtcNow, ct);
            }
            Assert.Equal(5, imported);
            Assert.Empty(context.ChangeTracker.Entries());
            Assert.Equal(new[] { 2, 2, 1 }, observer.BatchCounts);
            observer.BatchCounts.Clear();
            Assert.Equal(5, await ads.Upsert(chat, initialAdState, DateTime.UtcNow, ct));
            Assert.Empty(context.ChangeTracker.Entries());
            var entitiesPerAd = 2 + config.GetActive().LshBandCount;
            Assert.Equal(new[] { 2 * entitiesPerAd, 2 * entitiesPerAd, entitiesPerAd }, observer.BatchCounts);

            Assert.Equal(0, await messages.Upsert(chat, UploadedDataState.Existing, DateTime.UtcNow, ct));
            Assert.Equal(0, await ads.Upsert(chat, UploadedDataState.Existing, DateTime.UtcNow, ct));
            chat.Messages.Add(new TgMessage(6, DateTime.UtcNow, chat.Messages[0].TextEntities));
            Assert.Equal(1, await messages.Upsert(chat, UploadedDataState.Existing, DateTime.UtcNow, ct));
            Assert.Equal(1, await ads.Upsert(chat, UploadedDataState.Existing, DateTime.UtcNow, ct));
            Assert.Empty(context.ChangeTracker.Entries());
            Assert.Equal(6, await context.Messages.CountAsync(ct));
            Assert.Equal(6, await context.Ads.IgnoreQueryFilters().CountAsync(ct));
            Assert.Equal(6, await context.AdVectors.CountAsync(ct));
            Assert.Equal(6 * config.GetActive().LshBandCount, await context.LshBuckets.CountAsync(ct));

            var pending = new TgChat(42, "Test",
            [
                new TgMessage(long.MinValue, DateTime.UtcNow, [new TgTextEntry("#ищу", TgTextEntryType.HashTag)]),
                new TgMessage(0, DateTime.UtcNow, [new TgTextEntry("#ищу", TgTextEntryType.HashTag)]),
                new TgMessage(long.MaxValue, DateTime.UtcNow,
                    [new TgTextEntry(new string('a', 350) + "\uFFFE", TgTextEntryType.PlainText),
                     new TgTextEntry("#vacancy", TgTextEntryType.HashTag)])
            ]);
            Assert.Equal(3, await messages.Upsert(pending, UploadedDataState.Existing, DateTime.UtcNow, ct));
            Assert.Equal(1, await ads.Upsert(pending, UploadedDataState.Existing, DateTime.UtcNow, ct));
            Assert.Equal(0, await ads.Upsert(pending, UploadedDataState.Existing, DateTime.UtcNow, ct));
            Assert.Equal(9, await context.Messages.CountAsync(ct));
            Assert.Equal(7, await context.Ads.IgnoreQueryFilters().CountAsync(ct));
            Assert.Equal(7, await context.AdVectors.CountAsync(ct));
            Assert.Equal(7 * config.GetActive().LshBandCount, await context.LshBuckets.CountAsync(ct));
            var adTexts = await context.Ads.IgnoreQueryFilters().Select(ad => ad.Text).ToListAsync(ct);
            Assert.All(adTexts, text => Assert.DoesNotContain("\uFFFE", text));

            Directory.CreateDirectory(sourcePath);
            File.Copy(exportPath, Path.Combine(sourcePath, "chat.json"));
            var chatService = new TelegramChatPersistenceService(NullLogger<TelegramChatPersistenceService>.Instance, context);
            using var services = new ServiceCollection()
                .AddScoped(_ => messages)
                .AddScoped(_ => ads)
                .AddScoped(_ => chatService)
                .BuildServiceProvider();
            var importer = new TelegramChatImportService(NullLogger<TelegramChatImportService>.Instance, context,
                Options.Create(new UploadOptions { SourcePath = sourcePath, BatchSize = 2, MaxConcurrentFiles = 1 }),
                services.GetRequiredService<IServiceScopeFactory>(), ads, chatService, messages, null!);
            Assert.False(await context.Chats.AnyAsync(ct));
            Assert.Equal(0, await importer.ImportFromJson(ct));
            var recoveredChat = await context.Chats.SingleAsync(ct);
            Assert.Equal(chat.Id, recoveredChat.TelegramId);
            Assert.Equal(chat.Name, recoveredChat.Name);
        }
        finally
        {
            File.Delete(mappingPath);
            File.Delete(exportPath);
            if (Directory.Exists(sourcePath))
            {
                File.Delete(Path.Combine(sourcePath, "chat.json"));
                Directory.Delete(sourcePath);
            }
        }
    }

    private sealed class BatchObserver : SaveChangesInterceptor
    {
        public List<int> BatchCounts { get; } = [];

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            BatchCounts.Add(eventData.Context!.ChangeTracker.Entries().Count());
            return ValueTask.FromResult(result);
        }
    }
}
