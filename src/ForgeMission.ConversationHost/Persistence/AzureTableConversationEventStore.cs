using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.ConversationHost.Persistence;

/// <summary>
/// Row layout in one conversation partition: an "Event" row (<c>0-{sequence:D19}</c>, holding
/// <c>EventJson</c>/<c>Bodies</c>/<c>RunId</c>/<c>OccurredAtUtc</c>), an "Idempotency" receipt row
/// (<c>1-{eventId:N}</c>, holding <c>Sequence</c>/<c>EventJson</c>/<c>Bodies</c> and optional command or
/// local run fact receipt JSON), and
/// the one <c>s-state</c> row (journal <c>Version</c> plus the <c>ConversationState</c> JSON in
/// 64 KiB binary chunks). Every commit writes all of them in one entity-group transaction (Phase 54,
/// D3). Does not create the table — 350 IaC owns table existence in production; the Azurite test
/// fixture owns it there.
/// </summary>
public sealed class AzureTableConversationEventStore : IConversationEventStore
{
    private const string EventRowPrefix = "0-";
    private const string IdempotencyRowPrefix = "1-";
    private const string StateRowKey = "s-state";
    private const string StateVersionProperty = "Version";
    private const string StateChunkCountProperty = "StateChunks";
    private const string StateChunkPrefix = "State";
    private const int StateChunkBytes = 64 * 1024;
    private const string BodiesProperty = "Bodies";
    private const string LocalRunFactReceiptProperty = "LocalRunFactReceiptJson";

    private readonly TableClient _table;

    public AzureTableConversationEventStore(TableServiceClient tableServiceClient, ConversationStorageOptions options)
    {
        _table = tableServiceClient.GetTableClient(options.EventTableName);
    }

    public async Task<StoredConversationEvent?> FindByEventIdAsync(ConversationAddress address, Guid eventId, CancellationToken ct)
    {
        var raw = await FindIdempotencyRowAsync(address, eventId, ct);
        return raw is null
            ? null
            : new StoredConversationEvent(DeserializeEvent(raw.Value.EventJson), raw.Value.AcceptedCommandJson,
                ConversationBodyJson.DeserializeEvent(raw.Value.BodiesJson), raw.Value.LocalRunFactReceiptJson);
    }

    public async Task<StoredConversationState> ReadStateAsync(ConversationAddress address, CancellationToken ct)
    {
        var response = await _table.GetEntityIfExistsAsync<TableEntity>(address.PartitionKey, StateRowKey, cancellationToken: ct);
        if (!response.HasValue)
            return new StoredConversationState(0, new ConversationState(), null);

        var entity = response.Value!;
        var version = entity.GetInt32(StateVersionProperty)
            ?? throw new InvalidOperationException($"Conversation '{address}' state row has no {StateVersionProperty}.");
        return new StoredConversationState(version, ConversationStateCodec.Deserialize(ReadStateChunks(entity)),
            new StoredStateToken(version, entity.ETag.ToString()));
    }

    public async Task<StoredStateToken?> CommitAsync(
        ConversationAddress address, StoredStateToken? expected, ConversationState confirmed,
        IReadOnlyList<ConversationTransition> updates, CancellationToken ct)
    {
        var next = ConversationStateCodec.NextState(confirmed, updates);
        var nextVersion = (expected?.Version ?? 0) + updates.Count;
        var actions = new List<TableTransactionAction> { StateAction(address, expected, next, nextVersion) };
        foreach (var update in updates)
            actions.AddRange(EventActions(address, update));

        try
        {
            var response = await _table.SubmitTransactionAsync(actions, ct);
            return new StoredStateToken(nextVersion, await CommittedStateETagAsync(address, response.Value[0], ct));
        }
        catch (TableTransactionFailedException ex) when (IsStateConflict(ex))
        {
            return null;
        }
    }

    private static TableTransactionAction StateAction(
        ConversationAddress address, StoredStateToken? expected, ConversationState next, int nextVersion)
    {
        var json = ConversationStateCodec.Serialize(next);
        if (json.Length > ConversationJsonLimits.MaxStateJsonBytes)
            throw new InvalidOperationException(
                $"Conversation '{address}' state serializes to {json.Length} bytes, exceeding the " +
                $"{ConversationJsonLimits.MaxStateJsonBytes}-byte limit.");

        var entity = new TableEntity(address.PartitionKey, StateRowKey) { [StateVersionProperty] = nextVersion };
        WriteStateChunks(entity, json);
        return expected is null
            ? new TableTransactionAction(TableTransactionActionType.Add, entity)
            : new TableTransactionAction(TableTransactionActionType.UpdateReplace, entity, new ETag(expected.ETag));
    }

    private static IEnumerable<TableTransactionAction> EventActions(ConversationAddress address, ConversationTransition update)
    {
        foreach (var item in update.Events)
        {
            var @event = ValidateEvent(address, item.EventJson);
            ConversationJsonLimits.ValidateLocalRunFactReceipt(item.LocalRunFactReceiptJson, @event.EventId);

            var eventEntity = new TableEntity(address.PartitionKey, EventRowKey(@event.Sequence))
            {
                ["EventJson"] = item.EventJson,
                ["OccurredAtUtc"] = @event.OccurredAtUtc,
            };
            if (@event.RunId is { } runId)
                eventEntity["RunId"] = runId;
            if (item.BodiesJson is not null)
                eventEntity[BodiesProperty] = item.BodiesJson;

            var idempotencyEntity = new TableEntity(address.PartitionKey, IdempotencyRowKey(@event.EventId))
            {
                ["Sequence"] = @event.Sequence,
                ["EventJson"] = item.EventJson,
            };
            if (item.AcceptedCommandJson is not null)
                idempotencyEntity["AcceptedCommandJson"] = item.AcceptedCommandJson;
            if (item.LocalRunFactReceiptJson is not null)
                idempotencyEntity[LocalRunFactReceiptProperty] = item.LocalRunFactReceiptJson;
            if (item.BodiesJson is not null)
                idempotencyEntity[BodiesProperty] = item.BodiesJson;

            yield return new TableTransactionAction(TableTransactionActionType.Add, eventEntity);
            yield return new TableTransactionAction(TableTransactionActionType.Add, idempotencyEntity);
        }
    }

    // Integrity backstop only: the grain validates every one of these before raising a transition.
    private static ConversationEvent ValidateEvent(ConversationAddress address, string eventJson)
    {
        var @event = DeserializeEvent(eventJson);
        if (@event.ConversationId != address.ConversationId)
            throw new InvalidOperationException(
                $"Event conversation id '{@event.ConversationId}' does not match address '{address.ConversationId}'.");
        if (@event.Version != 1)
            throw new InvalidOperationException($"Unsupported ConversationEvent.Version {@event.Version}; only 1 is supported.");
        if (@event.Sequence <= 0)
            throw new InvalidOperationException($"ConversationEvent.Sequence must be positive; got {@event.Sequence}.");

        var byteCount = Encoding.UTF8.GetByteCount(eventJson);
        if (byteCount > ConversationJsonLimits.MaxInlineEventJsonBytes)
            throw new InvalidOperationException(
                $"ConversationEvent {@event.EventId} serializes to {byteCount} bytes, exceeding the " +
                $"{ConversationJsonLimits.MaxInlineEventJsonBytes}-byte inline limit.");
        return @event;
    }

    // The state row is always action 0, so a stale ETag (412) or a concurrent first write (409 on
    // the state Add) is reported there. A 409 on any later action means an event or receipt row
    // already exists under a matching state — never a conflict to retry.
    private static bool IsStateConflict(TableTransactionFailedException ex) =>
        ex.Status == (int)HttpStatusCode.PreconditionFailed ||
        (ex.Status == (int)HttpStatusCode.Conflict && ex.FailedTransactionActionIndex == 0);

    private async Task<string> CommittedStateETagAsync(ConversationAddress address, Response stateResponse, CancellationToken ct)
    {
        if (stateResponse.Headers.ETag is { } etag)
            return etag.ToString();

        var entity = await _table.GetEntityAsync<TableEntity>(address.PartitionKey, StateRowKey, cancellationToken: ct);
        return entity.Value.ETag.ToString();
    }

    private static void WriteStateChunks(TableEntity entity, byte[] json)
    {
        var chunks = 0;
        for (var offset = 0; offset < json.Length; offset += StateChunkBytes, chunks++)
            entity[$"{StateChunkPrefix}{chunks}"] = json.AsSpan(offset, Math.Min(StateChunkBytes, json.Length - offset)).ToArray();
        entity[StateChunkCountProperty] = chunks;
    }

    private static byte[] ReadStateChunks(TableEntity entity)
    {
        var count = entity.GetInt32(StateChunkCountProperty)
            ?? throw new InvalidOperationException($"State row has no {StateChunkCountProperty}.");
        using var buffer = new MemoryStream();
        for (var i = 0; i < count; i++)
            buffer.Write(entity.GetBinary($"{StateChunkPrefix}{i}")
                ?? throw new InvalidOperationException($"State row is missing chunk {i} of {count}."));
        return buffer.ToArray();
    }

    public async IAsyncEnumerable<ConversationEventRow> ReadAfterAsync(
        ConversationAddress address, long sequence, [EnumeratorCancellation] CancellationToken ct)
    {
        var lowerBound = EventRowKey(sequence + 1);
        var filter = TableClient.CreateQueryFilter(
            $"PartitionKey eq {address.PartitionKey} and RowKey ge {lowerBound} and RowKey lt {IdempotencyRowPrefix}");

        await foreach (var entity in _table.QueryAsync<TableEntity>(filter, cancellationToken: ct))
            yield return ReadRow(entity);
    }

    public async Task<ConversationEventRow[]> ReadRangeAsync(
        ConversationAddress address, long after, long through, int count, CancellationToken ct)
    {
        if (after < 0 || through < after || count <= 0)
            throw new ArgumentOutOfRangeException();

        var lowerBound = EventRowKey(after + 1);
        var upperBound = EventRowKey(through + 1);
        var filter = TableClient.CreateQueryFilter(
            $"PartitionKey eq {address.PartitionKey} and RowKey ge {lowerBound} and RowKey lt {upperBound}");
        var events = new List<ConversationEventRow>(count);
        await foreach (var entity in _table.QueryAsync<TableEntity>(filter, cancellationToken: ct))
        {
            events.Add(ReadRow(entity));
            if (events.Count == count) break;
        }
        return [.. events];
    }

    public async Task<ConversationEvent?> ReadLatestForRunAsync(ConversationAddress address, Guid runId, CancellationToken ct)
    {
        var filter = TableClient.CreateQueryFilter(
            $"PartitionKey eq {address.PartitionKey} and RowKey ge {EventRowPrefix} and RowKey lt {IdempotencyRowPrefix} and RunId eq {runId}");

        ConversationEvent? latest = null;
        await foreach (var entity in _table.QueryAsync<TableEntity>(filter, cancellationToken: ct))
        {
            var candidate = DeserializeEvent(entity.GetString("EventJson")!);
            if (candidate.Kind == ConversationEventKind.RunStatus)
                latest = candidate;
        }

        return latest;
    }

    private async Task<(long Sequence, string EventJson, string? AcceptedCommandJson, string? BodiesJson, string? LocalRunFactReceiptJson)?> FindIdempotencyRowAsync(
        ConversationAddress address, Guid eventId, CancellationToken ct)
    {
        var response = await _table.GetEntityIfExistsAsync<TableEntity>(
            address.PartitionKey, IdempotencyRowKey(eventId), cancellationToken: ct);

        return response.HasValue
            ? (response.Value!.GetInt64("Sequence")!.Value, response.Value!.GetString("EventJson")!,
               response.Value!.GetString("AcceptedCommandJson"), response.Value!.GetString(BodiesProperty),
               response.Value!.GetString(LocalRunFactReceiptProperty))
            : null;
    }

    private static ConversationEventRow ReadRow(TableEntity entity) =>
        new(DeserializeEvent(entity.GetString("EventJson")!), ConversationBodyJson.DeserializeEvent(entity.GetString(BodiesProperty)));

    private static ConversationEvent DeserializeEvent(string json)
        => JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.ConversationEvent)
           ?? throw new InvalidOperationException("Stored EventJson deserialized to null.");

    private static string EventRowKey(long sequence) => $"{EventRowPrefix}{sequence:D19}";
    private static string IdempotencyRowKey(Guid eventId) => $"{IdempotencyRowPrefix}{eventId:N}";
}
