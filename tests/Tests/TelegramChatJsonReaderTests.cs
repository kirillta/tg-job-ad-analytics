using System.Text;
using System.Text.Json;
using TgJobAdAnalytics.Models.Telegram;
using TgJobAdAnalytics.Models.Telegram.Enums;
using TgJobAdAnalytics.Services.Uploads;

namespace Tests;

public class TelegramChatJsonReaderTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadsBoundedBatchesWithMetadataInEitherOrder(bool metadataLast)
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.GetTempFileName();
        try
        {
            var messages = Enumerable.Range(1, 5).Select(id => new TgMessage(id, new DateTime(2026, 1, 1),
                [new TgTextEntry(new string('x', 70000) + " España 🚀", TgTextEntryType.PlainText)])).ToList();
            var array = JsonSerializer.Serialize(messages);
            var metadata = "\"id\":42,\"name\":\"Test\",\"unknown\":{\"messages\":[{}]}";
            var json = metadataLast ? $"{{\"messages\":{array},{metadata}}}" : $"{{{metadata},\"messages\":{array}}}";
            await File.WriteAllTextAsync(path, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), ct);
            var chat = await TelegramChatJsonReader.ReadMetadata(path, ct);
            Assert.Equal(42, chat.Id);
            Assert.Equal("Test", chat.Name);
            Assert.Empty(chat.Messages);
            await using var input = new TelegramChatJsonReader(path);
            var actual = new List<TgMessage>();
            var sizes = new List<int>();
            await foreach (var batch in input.ReadBatches(2, ct))
            {
                sizes.Add(batch.Count);
                actual.AddRange(batch);
            }
            Assert.Equal(new[] { 2, 2, 1 }, sizes);
            Assert.Equal(JsonSerializer.Serialize(messages), JsonSerializer.Serialize(actual));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("{\"id\":42,\"name\":\"Test\",\"messages\":[]}", false)]
    [InlineData("{\"id\":42,\"name\":\"Test\",\"messages\":[{}", true)]
    [InlineData("{\"id\":42,\"name\":\"Test\",\"messages\":[null]}", true)]
    [InlineData("{\"id\":42,\"name\":\"Test\"}", true)]
    [InlineData("{\"id\":42,\"name\":\"Test\",\"messages\":[]} trailing", true)]
    public async Task ValidatesExport(string json, bool invalid)
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, json, ct);
            async Task Read()
            {
                await using var input = new TelegramChatJsonReader(path);
                await foreach (var batch in input.ReadBatches(2, ct)) { }
            }
            if (invalid)
                await Assert.ThrowsAnyAsync<JsonException>(Read);
            else
                await Read();
        }
        finally { File.Delete(path); }
    }
    [Fact]
    public async Task YieldsBeforeEndOfFileAndHonorsCancellation()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, """{"id":42,"name":"Test","messages":[{"id":1},broken""", ct);
            await using var input = new TelegramChatJsonReader(path);
            await using var batches = input.ReadBatches(1, ct).GetAsyncEnumerator(ct);
            Assert.True(await batches.MoveNextAsync());
            Assert.Equal(1, Assert.Single(batches.Current).Id);
            await Assert.ThrowsAnyAsync<JsonException>(async () => await batches.MoveNextAsync());

            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            await using var cancelledInput = new TelegramChatJsonReader(path);
            await using var cancelled = cancelledInput.ReadBatches(1, cancellation.Token).GetAsyncEnumerator();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await cancelled.MoveNextAsync());
        }
        finally { File.Delete(path); }
    }
}
