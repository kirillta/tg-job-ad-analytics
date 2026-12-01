using System.Runtime.CompilerServices;
using System.Text.Json;
using TgJobAdAnalytics.Models.Telegram;

namespace TgJobAdAnalytics.Services.Uploads;

/// <summary>
/// Reads chat metadata and message batches without retaining the complete export.
/// </summary>
internal sealed class TelegramChatJsonReader : IAsyncDisposable
{
    /// <summary>
    /// Opens a Telegram JSON export for incremental reading.
    /// </summary>
    public TelegramChatJsonReader(string path)
        => _stream = new FileStream(path: path, mode: FileMode.Open, access: FileAccess.Read, share: FileShare.Read, bufferSize: 65536, useAsync: true);


    /// <summary>
    /// Reads the chat identifier and name, leaving its message collection empty.
    /// </summary>
    public static async Task<TgChat> ReadMetadata(string path, CancellationToken ct)
    {
        await using var input = new TelegramChatJsonReader(path);
        long? id = null;
        string? name = null;
        while (true)
        {
            var item = input.ReadNext(readMessages: false);
            if (item.Kind == ItemKind.MoreData)
            {
                await input.Fill(ct);
                continue;
            }

            if (item.Kind == ItemKind.End)
            {
                throw new JsonException("Chat id and name are required.");
            }

            if (item.Kind == ItemKind.Id)
            {
                id = item.Id;
            }

            if (item.Kind == ItemKind.Name)
            {
                name = item.Name;
            }

            if (id.HasValue && name is not null)
            {
                return new TgChat(id: id.Value, name: name, messages: []);
            }
        }
    }


    /// <summary>
    /// Enumerates messages in bounded batches and validates the export through its end.
    /// </summary>
    public async IAsyncEnumerable<List<TgMessage>> ReadBatches(int batchSize, [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        var batch = new List<TgMessage>(batchSize);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var item = ReadNext(readMessages: true);
            if (item.Kind == ItemKind.MoreData)
            {
                await Fill(ct);
                continue;
            }

            if (item.Kind == ItemKind.End)
            {
                break;
            }

            if (item.Kind != ItemKind.Message)
            {
                continue;
            }

            batch.Add(item.Message);

            if (batch.Count == batchSize)
            {
                yield return batch;
                batch = new List<TgMessage>(batchSize);
            }
        }

        if (batch.Count > 0)
        {
            yield return batch;
        }
    }


    private Item ReadNext(bool readMessages)
    {
        var reader = new Utf8JsonReader(_buffer.AsSpan(_consumed, _length - _consumed), _final, _state);
        if (!reader.Read())
        {
            if (_final && (!_rootEnded || !_sawMessages))
            {
                throw new JsonException("Incomplete chat export.");
            }

            return new Item(Kind: _final ? ItemKind.End : ItemKind.MoreData);
        }

        var item = ReadItem(ref reader, readMessages);
        if (item.Kind == ItemKind.MoreData)
        {
            return item;
        }

        _consumed += (int)reader.BytesConsumed;
        _state = reader.CurrentState;

        return item;
    }


    private Item ReadItem(ref Utf8JsonReader reader, bool readMessages)
    {
        switch (reader.CurrentDepth)
        {
            case 1:
            {
                return ReadChatProperty(ref reader);
            }
            case 2 when _inMessages && readMessages:
            {
                return ReadMessage(ref reader);
            }
            case 0 when reader.TokenType == JsonTokenType.EndObject:
            {
                _rootEnded = true;
                break;
            }
        }

        return new Item(Kind: ItemKind.Other);
    }


    private Item ReadChatProperty(ref Utf8JsonReader reader)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.PropertyName:
            {
                _property = reader.GetString();
                break;
            }
            case var _ when _property == "id":
            {
                return new Item(Kind: ItemKind.Id, Id: reader.GetInt64());
            }
            case var _ when _property == "name":
            {
                return new Item(Kind: ItemKind.Name, Name: reader.GetString());
            }
            case JsonTokenType.StartArray when _property == "messages":
            {
                _sawMessages = true;
                _inMessages = true;
                break;
            }
            case JsonTokenType.EndArray when _inMessages:
            {
                _inMessages = false;
                break;
            }
        }

        return new Item(Kind: ItemKind.Other);
    }


    private static Item ReadMessage(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("A message must be an object.");
        }

        if (!JsonDocument.TryParseValue(ref reader, out var document))
        {
            return new Item(Kind: ItemKind.MoreData);
        }

        using (document)
        {
            return new Item(Kind: ItemKind.Message, Message: document.RootElement.Deserialize<TgMessage>());
        }
    }


    private async Task Fill(CancellationToken ct)
    {
        if (_final)
        {
            throw new JsonException("Incomplete JSON value.");
        }

        var remaining = _length - _consumed;
        _buffer.AsSpan(_consumed, remaining).CopyTo(_buffer);

        if (remaining == _buffer.Length)
        {
            Array.Resize(ref _buffer, checked(_buffer.Length * 2));
        }

        _length = remaining;
        _consumed = 0;

        var count = await _stream.ReadAsync(_buffer.AsMemory(_length), ct);
        _length += count;
        _final = count == 0;

        if (_firstRead && _length >= 3)
        {
            if (_buffer[0] == 0xEF && _buffer[1] == 0xBB && _buffer[2] == 0xBF)
            {
                _consumed = 3;
            }

            _firstRead = false;
        }
    }


    /// <inheritdoc />
    public ValueTask DisposeAsync() => _stream.DisposeAsync();


    private enum ItemKind
    {
        MoreData,
        End,
        Other,
        Id,
        Name,
        Message
    }


    private readonly record struct Item(ItemKind Kind, long Id = 0, string? Name = null, TgMessage Message = default);

    private readonly FileStream _stream;
    private byte[] _buffer = new byte[65536];
    private int _length;
    private int _consumed;
    private bool _final;
    private JsonReaderState _state;
    private string? _property;
    private bool _inMessages;
    private bool _rootEnded;
    private bool _sawMessages;
    private bool _firstRead = true;
}
