using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Collections.Concurrent;
using TgJobAdAnalytics.Data;
using TgJobAdAnalytics.Data.Messages;
using TgJobAdAnalytics.Models.Telegram;
using TgJobAdAnalytics.Models.Telegram.Enums;
using TgJobAdAnalytics.Models.Uploads;
using TgJobAdAnalytics.Models.Uploads.Enums;
using TgJobAdAnalytics.Utils;
using TgJobAdAnalytics.Models.Stacks;
using TgJobAdAnalytics.Services.Stacks;

namespace TgJobAdAnalytics.Services.Uploads;

/// <summary>
/// Persists Telegram messages and their associated text entries / tags. Supports full ingestion and incremental mode
/// (only new messages) determined by <see cref="UploadedDataState"/>. Uses deterministic GUIDs to avoid duplicates and
/// batches inserts for performance.
/// </summary>
public sealed class TelegramMessagePersistenceService
{
    /// <summary>
    /// Initializes a new instance of the <see cref="TelegramMessagePersistenceService"/>.
    /// </summary>
    /// <param name="logger">Logger for diagnostics.</param>
    /// <param name="dbContext">Application database context.</param>
    /// <param name="options">Upload options controlling batch size and behavior.</param>
    /// <param name="parallelOptions">Parallel processing options for message transformation.</param>
    public TelegramMessagePersistenceService(ILogger<TelegramMessagePersistenceService> logger, ApplicationDbContext dbContext, IOptions<UploadOptions> options, IOptions<ParallelOptions> parallelOptions, ChannelStackMappingManager mappingManager)
    {
        _logger = logger;
        _mappingManager = mappingManager;
        _dbContext = dbContext;
        _options = options.Value;
        _parallelOptions = parallelOptions.Value;
    }


    /// <summary>
    /// Deletes all stored messages and commits the change.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task RemoveAll(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Cleaning all message data...");
        await _dbContext.Messages.ExecuteDeleteAsync(cancellationToken);
        await _dbContext.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("All message data has been removed");
    }


    /// <summary>
    /// Upserts messages for the provided chat according to the given upload state.
    /// </summary>
    /// <param name="chat">Telegram chat model containing messages.</param>
    /// <param name="state">Upload state (new vs existing) determining ingest strategy.</param>
    /// <param name="timeStamp">Timestamp used for created/updated audit fields.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Count of newly persisted message records.</returns>
    public async Task<int> Upsert(TgChat chat, UploadedDataState state, DateTime timeStamp, CancellationToken cancellationToken)
        => state switch
        {
            UploadedDataState.New => await AddAll(chat, timeStamp, cancellationToken),
            UploadedDataState.Existing => await AddOnlyNew(chat, timeStamp, cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
        };


    private Task<int> AddAll(TgChat chat, DateTime timeStamp, CancellationToken cancellationToken)
        => ProcessAndInsert(chat, chat.Messages, timeStamp, cancellationToken);


    private async Task<int> AddOnlyNew(TgChat chat, DateTime timeStamp, CancellationToken cancellationToken)
    {
        var incomingIds = chat.Messages.Select(message => message.Id).ToArray();
        var existingMessageTelegramIds = await _dbContext.Messages
            .Where(m => m.TelegramChatId == chat.Id && incomingIds.Contains(m.TelegramMessageId))
            .Select(m => m.TelegramMessageId)
            .ToHashSetAsync(cancellationToken);

        var targetMessages = chat.Messages
            .Where(m => !existingMessageTelegramIds.Contains(m.Id))
            .ToList();            
            
        return await ProcessAndInsert(chat, targetMessages, timeStamp, cancellationToken);
    }


    private async Task<int> ProcessAndInsert(TgChat chat, List<TgMessage> messages, DateTime timeStamp, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_options.BatchSize);
        var addedCount = 0;

        foreach (var chunk in messages.Chunk(_options.BatchSize))
            addedCount += await ProcessBatch(chat, chunk, timeStamp, cancellationToken);

        return addedCount;
    }


    private async Task<int> ProcessBatch(TgChat chat, TgMessage[] messages, DateTime timeStamp, CancellationToken cancellationToken)
    {
        var entryBag = new ConcurrentBag<MessageEntity>();
        var mode = await _mappingManager.GetAdSelectionMode(chat.Id);
        var parallelOptions = new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = _parallelOptions.MaxDegreeOfParallelism
        };

        Parallel.ForEach(messages, parallelOptions, tgMessage =>
        {
            var textEntries = ToRawEntries(tgMessage.TextEntities);
            if (textEntries.Count == 0)
                return;

            var tags = ToRawTags(tgMessage.TextEntities);
            if (tags.Count == 0 && mode == AdSelectionMode.Tagged)
                return;

            var deterministicId = DeterministicGuid.Create(Namespaces.Messages, $"{chat.Id}:{tgMessage.Id}");

            entryBag.Add(new MessageEntity
            {
                Id = deterministicId,
                TelegramChatId = chat.Id,
                TelegramMessageId = tgMessage.Id,
                TelegramMessageDate = tgMessage.Date,
                TextEntries = textEntries,
                Tags = tags,
                CreatedAt = timeStamp,
                UpdatedAt = timeStamp
            });
        });

        var entries = entryBag.ToList();
        var batchSize = _options.BatchSize;
        var addedCount = 0;
        for (int i = 0; i < entries.Count; i += batchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();

            int currentBatchSize = Math.Min(batchSize, entries.Count - i);
            var batch = entries.GetRange(i, currentBatchSize);

            var batchIds = batch.Select(e => e.Id).ToList();
            var existingIds = await _dbContext.Messages
                .Where(m => batchIds.Contains(m.Id))
                .Select(m => m.Id)
                .ToHashSetAsync(cancellationToken);

            var newBatch = batch.Where(e => !existingIds.Contains(e.Id)).ToList();
            if (newBatch.Count == 0)
                continue;
        
            await _dbContext.Messages.AddRangeAsync(newBatch, cancellationToken);
            using var writeLock = await SqliteWriteLock.Acquire(cancellationToken);
            await _dbContext.SaveChangesAsync(cancellationToken);
            _dbContext.ChangeTracker.Clear();

            addedCount += newBatch.Count;
        }
            
        _logger.LogInformation("Added {AddedCount} messages to the database", addedCount);

        return addedCount;


        static List<string> ToRawTags(List<TgTextEntry> entries)
        {
            var results = new List<string>(entries.Count);
            foreach (var entry in entries)
            {
                if (string.IsNullOrEmpty(entry.Text))
                    continue;

                if (entry.Type == TgTextEntryType.HashTag)
                    results.Add(entry.Text.ToLowerInvariant());
            }

            return results;
        }


        static List<KeyValuePair<TgTextEntryType, string>> ToRawEntries(List<TgTextEntry> entries)
        {
            if (entries == null || entries.Count == 0)
                return [];

            var results = new List<KeyValuePair<TgTextEntryType, string>>(entries.Count);
            foreach (var entry in entries)
            {
                if (string.IsNullOrEmpty(entry.Text))
                    continue;

                results.Add(new KeyValuePair<TgTextEntryType, string>(entry.Type, entry.Text));
            }

            return results;
        }
    }

    
    private readonly ApplicationDbContext _dbContext;
    private readonly ChannelStackMappingManager _mappingManager;
    private readonly ILogger<TelegramMessagePersistenceService> _logger;
    private readonly UploadOptions _options;
    private readonly ParallelOptions _parallelOptions;
}
