using System.Text.Json;
using HeyGenda.Core.Cloud;
using HeyGenda.Core.Spaces;
using HeyGenda.Core.Tasks;
using Microsoft.Data.Sqlite;

namespace HeyGenda.Persistence;

/// <summary>
/// Todelora Spaces live in todo.db (schema 7) next to tasks and tags, so they share the backup, the Cloud Sync outbox
/// and one transaction per change.
/// </summary>
public sealed partial class SqliteTaskStore : ISpaceStore
{
    private static readonly JsonSerializerOptions SpaceJson = TodoTransfer.CreateOptions();

    public Task<SpaceSnapshot> LoadSpacesAsync(CancellationToken cancellationToken) =>
        LockedAsync(async c =>
        {
            var snapshot = new SpaceSnapshot();
            snapshot.Configs.AddRange(await ReadAllAsync<SpaceConfig>(c, "SELECT json FROM space_configs", cancellationToken).ConfigureAwait(false));
            snapshot.Items.AddRange(await ReadAllAsync<SpaceItem>(c, "SELECT json FROM space_items", cancellationToken).ConfigureAwait(false));
            return snapshot;
        }, cancellationToken);

    public Task ApplySpacesAsync(SpaceChangeSet changes, CancellationToken cancellationToken) =>
        InTransactionAsync(async (c, tx) =>
        {
            // A Space enabled again after it was deleted is a new create (the cloud revives sp_<template> as the next
            // version), never a patch of the deleted record.
            foreach (var config in changes.UpsertConfigs)
            {
                if (!await ExistsAsync(c, tx, "space_configs", config.Id, cancellationToken).ConfigureAwait(false))
                    await ExecAsync(c, tx, "DELETE FROM sync_state WHERE entity_type = $type AND entity_id = $id", cancellationToken,
                        ("$type", CloudKinds.SpaceConfig), ("$id", config.Id)).ConfigureAwait(false);
            }

            await WriteSpacesAsync(c, tx, changes, cancellationToken).ConfigureAwait(false);
            if (Recording)
            {
                foreach (var config in changes.UpsertConfigs)
                    await EnqueueAsync(c, tx, CloudKinds.SpaceConfig, config.Id, false, cancellationToken).ConfigureAwait(false);
                foreach (var item in changes.UpsertItems)
                    await EnqueueAsync(c, tx, CloudKinds.SpaceItem, item.Id, false, cancellationToken).ConfigureAwait(false);
                foreach (var id in changes.DeleteConfigs)
                    await EnqueueAsync(c, tx, CloudKinds.SpaceConfig, id, true, cancellationToken).ConfigureAwait(false);
                foreach (var id in changes.DeleteItems)
                    await EnqueueAsync(c, tx, CloudKinds.SpaceItem, id, true, cancellationToken).ConfigureAwait(false);
            }
        }, cancellationToken);

    public Task ApplyRemoteSpacesAsync(SpaceChangeSet changes, IReadOnlyCollection<SyncVersion> versions, CancellationToken cancellationToken) =>
        InTransactionAsync(async (c, tx) =>
        {
            await WriteSpacesAsync(c, tx, changes, cancellationToken).ConfigureAwait(false);
            foreach (var v in versions)
                await PutVersionAsync(c, tx, v, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    private static async Task WriteSpacesAsync(SqliteConnection c, SqliteTransaction tx, SpaceChangeSet changes, CancellationToken cancellationToken)
    {
        foreach (var config in changes.UpsertConfigs)
        {
            await ExecAsync(c, tx, "INSERT INTO space_configs(id, json) VALUES ($id, $json) ON CONFLICT(id) DO UPDATE SET json = excluded.json",
                cancellationToken, ("$id", config.Id), ("$json", JsonSerializer.Serialize(config, SpaceJson))).ConfigureAwait(false);
        }

        foreach (var item in changes.UpsertItems)
        {
            await ExecAsync(c, tx, "INSERT INTO space_items(id, space_id, json) VALUES ($id, $space, $json) ON CONFLICT(id) DO UPDATE SET json = excluded.json",
                cancellationToken, ("$id", item.Id), ("$space", item.SpaceId), ("$json", JsonSerializer.Serialize(item, SpaceJson))).ConfigureAwait(false);
        }

        foreach (var id in changes.DeleteItems.Concat(changes.DropItems))
            await ExecAsync(c, tx, "DELETE FROM space_items WHERE id = $id", cancellationToken, ("$id", id)).ConfigureAwait(false);
        foreach (var id in changes.DeleteConfigs)
            await ExecAsync(c, tx, "DELETE FROM space_configs WHERE id = $id", cancellationToken, ("$id", id)).ConfigureAwait(false);

        // Dropped items are gone locally and in the cloud (or never reached it): forget their sync bookkeeping.
        foreach (var id in changes.DropItems)
            await ForgetAsync(c, tx, CloudKinds.SpaceItem, id, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> ExistsAsync(SqliteConnection c, SqliteTransaction tx, string table, string id, CancellationToken cancellationToken)
    {
        await using var command = c.CreateCommand();
        command.Transaction = tx;
        command.CommandText = $"SELECT 1 FROM {table} WHERE id = $id";
        command.Parameters.AddWithValue("$id", id);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
    }
}
