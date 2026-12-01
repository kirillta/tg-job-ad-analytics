using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using TgJobAdAnalytics.Data;
using TgJobAdAnalytics.Data.Messages;
using TgJobAdAnalytics.Data.Vectors;
using TgJobAdAnalytics.Models.Messages;
using TgJobAdAnalytics.Models.Vectors;
using TgJobAdAnalytics.Services.Messages;
using TgJobAdAnalytics.Services.Vectors;

namespace Tests;

public class PersistentDeduplicationTests
{
    [Fact]
    public async Task KeepsEarlierPageMatchesAndPreservesMissingVectorBehavior()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        var observer = new VectorQueryObserver();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).AddInterceptors(observer).Options;
        await using var context = new ApplicationDbContext(options);
        await context.Database.EnsureCreatedAsync(ct);
        var vectorOptions = Options.Create(new VectorizationOptions
        {
            CurrentVersion = 1,
            HashFunctionCount = 1,
            LshBandCount = 1
        });
        var config = new OptionVectorizationConfig(vectorOptions);
        var ads = Enumerable.Range(0, 901).Select(index => new AdEntity
        {
            Id = Guid.NewGuid(),
            Date = new DateOnly(2026, 12, 1).AddDays(-index)
        }).ToList();
        var vectors = ads.Select((ad, index) => CreateVector(ad.Id, (uint)index + 1, version: 1)).ToList();
        var duplicate = new AdEntity { Id = Guid.NewGuid() };
        var missing = new AdEntity { Id = Guid.NewGuid() };
        var otherVersion = new AdEntity { Id = Guid.NewGuid() };
        ads.AddRange([duplicate, missing, otherVersion]);
        vectors.Add(CreateVector(duplicate.Id, signature: 1, version: 1));
        vectors.Add(CreateVector(otherVersion.Id, signature: 1, version: 2));
        context.AdVectors.AddRange(vectors);
        await context.SaveChangesAsync(ct);
        context.ChangeTracker.Clear();
        observer.QueryCount = 0;

        var calculator = new SimilarityCalculator(Options.Create(new ParallelOptions()), vectorOptions,
            new MinHashVectorizer(config), new VectorIndex(context, config), new VectorStore(context, config), config);
        var result = await calculator.DistinctPersistent(ads, ct);

        Assert.Equal(ads.Where(ad => ad.Id != duplicate.Id).Select(ad => ad.Id), result.Select(ad => ad.Id));
        Assert.Contains(ads[0], result);
        Assert.Contains(missing, result);
        Assert.Contains(otherVersion, result);
        Assert.Equal(2, observer.QueryCount);
        Assert.Empty(context.ChangeTracker.Entries());
        Assert.Equal(vectors.Count, await context.AdVectors.CountAsync(ct));
        Assert.Equal(0, await context.LshBuckets.CountAsync(ct));

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        observer.QueryCount = 0;
        observer.OnQuery = count =>
        {
            if (count == 2)
            {
                cancellation.Cancel();
            }
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => calculator.DistinctPersistent(ads, cancellation.Token));
    }


    private static AdVectorEntity CreateVector(Guid adId, uint signature, int version)
        => new()
        {
            AdId = adId,
            Version = version,
            Dim = 1,
            Signature = SignatureSerializer.ToBytes([signature])
        };


    private sealed class VectorQueryObserver : DbCommandInterceptor
    {
        public int QueryCount { get; set; }

        public Action<int>? OnQuery { get; set; }


        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM \"AdVectors\"", StringComparison.Ordinal))
            {
                QueryCount++;
                OnQuery?.Invoke(QueryCount);
            }

            return ValueTask.FromResult(result);
        }
    }
}
