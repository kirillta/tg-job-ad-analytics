using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using TgJobAdAnalytics.Data;
using TgJobAdAnalytics.Data.Messages;
using TgJobAdAnalytics.Data.Salaries;
using TgJobAdAnalytics.Models.Reports;
using TgJobAdAnalytics.Models.Reports.Metadata;
using TgJobAdAnalytics.Models.Stacks;
using TgJobAdAnalytics.Services.Reports.Html;
using TgJobAdAnalytics.Services.Stacks;

namespace Tests;

public class DataSourceReportingTests
{
    [Fact]
    public async Task ReportIncludesImportedJobChannelsWithoutChatMetadata()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var context = new ApplicationDbContext(options);
        await context.Database.EnsureCreatedAsync(ct);
        var date = new DateOnly(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1).AddDays(-1);
        foreach (var chatId in new[] { 1, 2, 4 })
        {
            var message = new MessageEntity { Id = Guid.NewGuid(), TelegramChatId = chatId, TelegramMessageId = 1,
                TelegramMessageDate = date.ToDateTime(TimeOnly.MinValue) };
            var ad = new AdEntity { Id = Guid.NewGuid(), MessageId = message.Id, IsUnique = true, Date = date };
            context.Messages.Add(message);
            context.Ads.Add(ad);
            context.Salaries.Add(new SalaryEntity { AdId = ad.Id, Date = date });
        }

        context.Chats.Add(new ChatEntity { TelegramId = 2, Name = "Persisted name" });
        await context.SaveChangesAsync(ct);
        var mappingPath = Path.GetTempFileName();
        try
        {
            var configuredChannels = new ChannelStackMapping
            {
                Channels =
                [
                    new ChannelStackEntry { ChatId = 1, Channel = "Python Jobs", StackName = "python", AdSelectionMode = AdSelectionMode.JobChannel },
                    new ChannelStackEntry { ChatId = 2, Channel = "Java Jobs", StackName = "jvm", AdSelectionMode = AdSelectionMode.JobChannel },
                    new ChannelStackEntry { ChatId = 3, Channel = "Not imported", StackName = "python" }
                ]
            };
            await File.WriteAllTextAsync(mappingPath, System.Text.Json.JsonSerializer.Serialize(configuredChannels), ct);
            var factory = Substitute.For<IDbContextFactory<ApplicationDbContext>>();
            factory.CreateDbContextAsync(Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult(new ApplicationDbContext(options)));
            var mapping = new ChannelStackMappingManager(NullLogger<ChannelStackMappingManager>.Instance, factory,
                Options.Create(new StackMappingOptions { MappingFilePath = mappingPath }));
            var exporter = new HtmlReportExporter(context, Options.Create(new ReportPrinterOptions()), null!,
                Options.Create(new SiteMetadataOptions()), null!, null!, null!, null!, null!, mapping);

            var sources = exporter.BuildDataSourceModels();
            Assert.Equal(new long[] { 1, 2, 4 }, sources.Select(source => source.Id).Order().ToArray());
            Assert.Equal("Python Jobs", sources.Single(source => source.Id == 1).Name);
            Assert.Equal("Persisted name", sources.Single(source => source.Id == 2).Name);
            Assert.Equal("4", sources.Single(source => source.Id == 4).Name);
            Assert.All(sources, source =>
            {
                Assert.Equal(1, source.ProcessedMessages);
                Assert.Equal(1, source.ExtractedSalaries);
                Assert.Equal(1, source.LastMonthSalaries);
                Assert.Equal(date, source.MinimalDate);
            });
            Assert.Equal(1, await context.Chats.CountAsync(ct));
        }
        finally
        {
            File.Delete(mappingPath);
        }
    }
}
