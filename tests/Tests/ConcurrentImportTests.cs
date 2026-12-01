using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using TgJobAdAnalytics.Data;
using TgJobAdAnalytics.Data.Messages;
using TgJobAdAnalytics.Models.Messages;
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

public class ConcurrentImportTests
{
    [Fact]
    public async Task ConcurrentAdBatchesWaitForWriterInsteadOfTimingOut()
    {
        var ct = TestContext.Current.CancellationToken;
        var databasePath = Path.Combine(Path.GetTempPath(), $"import-{Guid.NewGuid():N}.db");
        var mappingPath = Path.GetTempFileName();
        try
        {
            var options = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite($"Data Source={databasePath};Default Timeout=1;Pooling=False").Options;
            await using (var setup = new ApplicationDbContext(options))
            {
                await setup.Database.EnsureCreatedAsync(ct);
                await setup.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", ct);
                setup.Messages.AddRange(Enumerable.Range(1, 2).Select(chatId => new MessageEntity
                {
                    Id = Guid.NewGuid(),
                    TelegramChatId = chatId,
                    TelegramMessageId = 1,
                    Tags = ["#vacancy"],
                    TextEntries = [new(TgTextEntryType.PlainText, new string('a', 350)), new(TgTextEntryType.HashTag, "#vacancy")]
                }));
                await setup.SaveChangesAsync(ct);
            }

            await File.WriteAllTextAsync(mappingPath,
                """{"channels":[{"chatId":1,"stack":"dotnet"},{"chatId":2,"stack":"dotnet"}]}""", ct);
            var factory = Substitute.For<IDbContextFactory<ApplicationDbContext>>();
            factory.CreateDbContextAsync(Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult(new ApplicationDbContext(options)));
            var mapping = new ChannelStackMappingManager(NullLogger<ChannelStackMappingManager>.Instance,
                factory, Options.Create(new StackMappingOptions { MappingFilePath = mappingPath }));
            await mapping.Update();
            var observer = new HoldFirstTransaction();
            var concurrentOptions = new DbContextOptionsBuilder<ApplicationDbContext>(options).AddInterceptors(observer).Options;
            await using var firstContext = new ApplicationDbContext(concurrentOptions);
            await using var secondContext = new ApplicationDbContext(concurrentOptions);
            var firstService = CreateAdService(firstContext, mapping);
            var secondService = CreateAdService(secondContext, mapping);
            var first = Task.Run(() => firstService.Upsert(new TgChat(id: 1, name: "First", messages: []), UploadedDataState.New, DateTime.UtcNow, ct), ct);
            await observer.Started.Task.WaitAsync(ct);
            var second = Task.Run(() => secondService.Upsert(new TgChat(id: 2, name: "Second", messages: []), UploadedDataState.New, DateTime.UtcNow, ct), ct);
            Assert.Equal(new[] { 1, 1 }, await Task.WhenAll(first, second));
            await using var verification = new ApplicationDbContext(options);
            Assert.Equal(2, await verification.Ads.IgnoreQueryFilters().CountAsync(ct));
            Assert.Equal(2, await verification.AdVectors.CountAsync(ct));
            Assert.Equal(4, await verification.LshBuckets.CountAsync(ct));
        }
        finally
        {
            File.Delete(mappingPath);
            File.Delete(databasePath);
            File.Delete(databasePath + "-wal");
            File.Delete(databasePath + "-shm");
        }
    }


    private static TelegramAdPersistenceService CreateAdService(ApplicationDbContext context, ChannelStackMappingManager mapping)
    {
        var config = new OptionVectorizationConfig(Options.Create(new VectorizationOptions { HashFunctionCount = 10, LshBandCount = 2 }));
        return new TelegramAdPersistenceService(NullLogger<TelegramAdPersistenceService>.Instance, context,
            Options.Create(new ParallelOptions { MaxDegreeOfParallelism = 1 }), Options.Create(new UploadOptions { BatchSize = 1 }),
            new MinHashVectorizer(config), new VectorStore(context, config), new VectorIndex(context, config),
            new ChannelStackResolverFactory(NullLoggerFactory.Instance, context, mapping), mapping, null!);
    }


    private sealed class HoldFirstTransaction : DbTransactionInterceptor
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);


        public override async ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection,
            TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _count) == 1)
            {
                Started.SetResult();
                await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
            }

            return result;
        }


        private int _count;
    }
}
