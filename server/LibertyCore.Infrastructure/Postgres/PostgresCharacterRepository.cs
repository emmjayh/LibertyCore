using System.Security.Cryptography;
using System.Text;
using LibertyCore.Shared.Persistence;
using Npgsql;
using NpgsqlTypes;

namespace LibertyCore.Infrastructure.Postgres;

/// <summary>
/// Pooled <see cref="NpgsqlDataSource"/> character repository implementing <see cref="ICharacterRepository"/>
/// with zero-ceremony parameterized SQL and clean delegation to <see cref="PostgresAccountDirectory"/>,
/// <see cref="PostgresWorldRegistry"/>, and <see cref="PostgresGameplayStore"/>.
/// </summary>
public sealed class PostgresCharacterRepository(
    NpgsqlDataSource dataSource,
    PostgresSchemaInitializer schemaInitializer,
    PostgresAccountDirectory accounts,
    PostgresWorldRegistry worlds,
    PostgresGameplayStore gameplay,
    IGameDataRepository? gameDataRepository = null) : ICharacterRepository, IDisposable
{
    public PostgresGameplayStore Gameplay => gameplay;

    // Defensive fallbacks used only when zones.json is unavailable during early bootstrap.
    private const int FallbackTutorialZoneId = 20202;
    private const float FallbackTutorialSpawnX = -856133.625f;
    private const float FallbackTutorialSpawnY = 630478.1875f;
    private const float FallbackTutorialSpawnZ = -51117.01171875f;
    private const int FallbackYaw = 37864;
    private const int FallbackMaxHp = 5562;
    private const int FallbackMaxMp = 3000;

    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _schemaInitialized;

    public void Dispose() => _initLock.Dispose();

    private async Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        if (_schemaInitialized)
        {
            return;
        }

        await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_schemaInitialized)
            {
                await schemaInitializer.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
                _schemaInitialized = true;
            }
        }
        finally
        {
            _initLock.Release();
        }
    }

    private const string CharacterColumns = """
        character_id, character_guid, account_id, world_id, world_code, slot_index, name, body_type,
        appearance_blob, level, experience, zone_id, pos_x, pos_y, pos_z, yaw,
        current_hp, max_hp, current_mp, max_mp, guild_name, last_transfer_ticket, created_at, last_played_at
        """;

    public async Task<AccountEntity> UpsertAccountAsync(
        string accountId,
        Guid accountGuid,
        string username,
        string? steamId,
        string authProvider,
        string? sessionToken,
        DateTimeOffset? sessionExpiresAt,
        CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        return await accounts.UpsertAccountAsync(
            accountId,
            accountGuid,
            username,
            steamId,
            authProvider,
            sessionToken,
            sessionExpiresAt,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<WorldServerEntity>> ListWorldServersAsync(CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        return await worlds.ListWorldServersAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<CharacterEntity>> ListCharactersAsync(string accountId, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlConnection conn = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        List<CharacterEntity> list = await QueryCharactersForAccountAsync(conn, accountId, cancellationToken).ConfigureAwait(false);

        // If this canonical local account has 0 characters, adopt any characters previously created under
        // rotated Device-Tag / ClientGuid local account IDs (dev-%, client:%, local-dev-account) so players
        // never lose characters across updates or server restarts.
        if (list.Count == 0 && IsLocalDevAccountId(accountId))
        {
            bool adopted = await AdoptOrphanedLocalCharactersAsync(conn, accountId, cancellationToken).ConfigureAwait(false);
            if (adopted)
            {
                list = await QueryCharactersForAccountAsync(conn, accountId, cancellationToken).ConfigureAwait(false);
            }
        }

        foreach (CharacterEntity character in list)
        {
            await PostgresGameplayStore.HydrateCharacterLoadoutAsync(conn, character, cancellationToken).ConfigureAwait(false);
        }

        return list;
    }

    private static bool IsLocalDevAccountId(string accountId) =>
        accountId.StartsWith("dev-", StringComparison.OrdinalIgnoreCase) ||
        accountId.StartsWith("client:", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(accountId, "local-dev-account", StringComparison.OrdinalIgnoreCase);

    private static async Task<List<CharacterEntity>> QueryCharactersForAccountAsync(
        NpgsqlConnection conn,
        string accountId,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            $"SELECT {CharacterColumns} FROM characters WHERE account_id = $1 ORDER BY slot_index, created_at",
            conn);
        cmd.Parameters.AddWithValue(accountId);

        var list = new List<CharacterEntity>();
        await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(ReadCharacter(r));
        }

        return list;
    }

    private static async Task<bool> AdoptOrphanedLocalCharactersAsync(
        NpgsqlConnection conn,
        string targetAccountId,
        CancellationToken cancellationToken)
    {
        await using NpgsqlTransaction tx = await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await PostgresAccountDirectory.EnsureAccountExistsAsync(conn, tx, targetAccountId, DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);

        var orphans = new List<(long CharacterId, int WorldId)>();
        await using (var selectCmd = new NpgsqlCommand("""
            SELECT character_id, world_id
            FROM characters
            WHERE account_id <> $1
              AND (account_id LIKE 'dev-%' OR account_id LIKE 'client:%' OR account_id = 'local-dev-account')
            ORDER BY last_played_at DESC, created_at DESC
            """, conn, tx))
        {
            selectCmd.Parameters.AddWithValue(targetAccountId);
            await using NpgsqlDataReader reader = await selectCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                orphans.Add((reader.GetInt64(0), reader.GetInt32(1)));
            }
        }

        if (orphans.Count == 0)
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }

        // Assign distinct sequential slot_index values per world_id (0, 1, 2, ...) to satisfy
        // the unique (account_id, world_id, slot_index) constraint cleanly.
        var nextSlotByWorld = new Dictionary<int, int>();
        foreach ((long charId, int worldId) in orphans)
        {
            int slot = nextSlotByWorld.TryGetValue(worldId, out int cur) ? cur : 0;
            nextSlotByWorld[worldId] = slot + 1;

            await using var updateCmd = new NpgsqlCommand(
                "UPDATE characters SET account_id = $1, slot_index = $2 WHERE character_id = $3",
                conn,
                tx);
            updateCmd.Parameters.AddWithValue(targetAccountId);
            updateCmd.Parameters.AddWithValue(slot);
            updateCmd.Parameters.AddWithValue(charId);
            await updateCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> IsNameAvailableAsync(int worldCode, string characterName, CancellationToken cancellationToken)
    {
        string normalized = characterName.Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return false;
        }

        await using NpgsqlCommand cmd = dataSource.CreateCommand(
            "SELECT EXISTS (SELECT 1 FROM characters WHERE LOWER(name) = LOWER($1))");
        cmd.Parameters.AddWithValue(normalized);
        object? result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is bool exists && !exists;
    }

    public async Task<CharacterEntity> CreateCharacterAsync(
        string accountId,
        int worldId,
        int worldCode,
        string characterName,
        int bodyType,
        byte[] appearanceBlob,
        CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string cleanName = string.IsNullOrWhiteSpace(characterName) ? "Adventurer" : characterName.Trim();
        int resolvedWorldId = worldId > 0 ? worldId : PostgresSchemaInitializer.DefaultWorldId;
        int resolvedWorldCode = worldCode > 0 ? worldCode : PostgresSchemaInitializer.DefaultWorldCode;

        int spawnZoneId = FallbackTutorialZoneId;
        float spawnX = FallbackTutorialSpawnX;
        float spawnY = FallbackTutorialSpawnY;
        float spawnZ = FallbackTutorialSpawnZ;
        int spawnYaw = FallbackYaw;
        if (gameDataRepository is not null &&
            gameDataRepository.Zones.TryGetValue(spawnZoneId, out ZoneTemplateRecord? tutorialZone))
        {
            spawnX = tutorialZone.PosX;
            spawnY = tutorialZone.PosY;
            spawnZ = tutorialZone.PosZ;
            spawnYaw = tutorialZone.Yaw;
        }

        await using NpgsqlConnection conn = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlTransaction tx = await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await PostgresAccountDirectory.EnsureAccountExistsAsync(conn, tx, accountId, now, cancellationToken).ConfigureAwait(false);
        await PostgresWorldRegistry.EnsureWorldExistsAsync(conn, tx, resolvedWorldId, resolvedWorldCode, cancellationToken).ConfigureAwait(false);

        int nextSlot;
        await using (var slotCmd = new NpgsqlCommand(
            "SELECT COALESCE(MAX(slot_index) + 1, 0) FROM characters WHERE account_id = $1 AND world_id = $2",
            conn,
            tx))
        {
            slotCmd.Parameters.AddWithValue(accountId);
            slotCmd.Parameters.AddWithValue(resolvedWorldId);
            nextSlot = Convert.ToInt32(await slotCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
        }

        long characterId = GenerateCharacterId(accountId, cleanName, nextSlot);
        long characterGuid = GenerateCharacterGuid(characterId);

        CharacterEntity created;
        await using (var insertCmd = new NpgsqlCommand($"""
            INSERT INTO characters ({CharacterColumns})
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, 1, 0, $10, $11, $12, $13, $14, $15, $15, $16, $16, '', '', $17, $17)
            RETURNING {CharacterColumns}
            """, conn, tx))
        {
            insertCmd.Parameters.AddWithValue(characterId);
            insertCmd.Parameters.AddWithValue(characterGuid);
            insertCmd.Parameters.AddWithValue(accountId);
            insertCmd.Parameters.AddWithValue(resolvedWorldId);
            insertCmd.Parameters.AddWithValue(resolvedWorldCode);
            insertCmd.Parameters.AddWithValue(nextSlot);
            insertCmd.Parameters.AddWithValue(cleanName);
            insertCmd.Parameters.AddWithValue(bodyType);
            insertCmd.Parameters.AddWithValue(NpgsqlDbType.Bytea, appearanceBlob ?? []);
            insertCmd.Parameters.AddWithValue(spawnZoneId);
            insertCmd.Parameters.AddWithValue(spawnX);
            insertCmd.Parameters.AddWithValue(spawnY);
            insertCmd.Parameters.AddWithValue(spawnZ);
            insertCmd.Parameters.AddWithValue(spawnYaw);
            insertCmd.Parameters.AddWithValue(FallbackMaxHp);
            insertCmd.Parameters.AddWithValue(FallbackMaxMp);
            insertCmd.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, now);

            await using NpgsqlDataReader reader = await insertCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            created = ReadCharacter(reader);
        }

        await PostgresGameplayStore.SeedStarterLoadoutAsync(conn, tx, characterId, now, gameDataRepository, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);

        await PostgresGameplayStore.HydrateCharacterLoadoutAsync(conn, created, cancellationToken).ConfigureAwait(false);
        return created;
    }

    public async Task<CharacterEntity?> GetByCharacterIdAsync(ulong characterId, CancellationToken cancellationToken)
    {
        await using NpgsqlConnection conn = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            $"SELECT {CharacterColumns} FROM characters WHERE character_id = $1",
            conn);
        cmd.Parameters.AddWithValue(unchecked((long)characterId));
        return await ReadSingleHydratedAsync(conn, cmd, cancellationToken).ConfigureAwait(false);
    }

    public async Task<CharacterEntity?> GetByTransferTicketAsync(string transferTicket, CancellationToken cancellationToken)
    {
        await using NpgsqlConnection conn = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            $"SELECT {CharacterColumns} FROM characters WHERE last_transfer_ticket = $1 ORDER BY last_played_at DESC LIMIT 1",
            conn);
        cmd.Parameters.AddWithValue(transferTicket);
        return await ReadSingleHydratedAsync(conn, cmd, cancellationToken).ConfigureAwait(false);
    }

    public async Task<CharacterEntity?> GetMostRecentAsync(string? accountId, CancellationToken cancellationToken)
    {
        await using NpgsqlConnection conn = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        NpgsqlCommand cmd;
        if (!string.IsNullOrWhiteSpace(accountId))
        {
            cmd = new NpgsqlCommand(
                $"SELECT {CharacterColumns} FROM characters WHERE account_id = $1 ORDER BY last_played_at DESC LIMIT 1",
                conn);
            cmd.Parameters.AddWithValue(accountId);
        }
        else
        {
            cmd = new NpgsqlCommand(
                $"SELECT {CharacterColumns} FROM characters ORDER BY last_played_at DESC LIMIT 1",
                conn);
        }

        await using (cmd)
        {
            return await ReadSingleHydratedAsync(conn, cmd, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task SetTransferTicketAsync(ulong characterId, string transferTicket, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand cmd = dataSource.CreateCommand(
            "UPDATE characters SET last_transfer_ticket = $2, last_played_at = $3 WHERE character_id = $1");
        cmd.Parameters.AddWithValue(unchecked((long)characterId));
        cmd.Parameters.AddWithValue(transferTicket);
        cmd.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, DateTimeOffset.UtcNow);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> UpdateCharacterNameAsync(ulong characterId, string newName, CancellationToken cancellationToken)
    {
        string cleanName = newName.Trim();
        if (string.IsNullOrWhiteSpace(cleanName))
        {
            return false;
        }

        await using NpgsqlCommand cmd = dataSource.CreateCommand("""
            UPDATE characters
            SET name = $2, last_played_at = $3
            WHERE character_id = $1
              AND NOT EXISTS (SELECT 1 FROM characters WHERE LOWER(name) = LOWER($2) AND character_id <> $1)
            """);
        cmd.Parameters.AddWithValue(unchecked((long)characterId));
        cmd.Parameters.AddWithValue(cleanName);
        cmd.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, DateTimeOffset.UtcNow);
        int affected = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return affected > 0;
    }

    public async Task UpdateCharacterPositionAsync(
        ulong characterId,
        int zoneId,
        float x,
        float y,
        float z,
        CancellationToken cancellationToken)
    {
        await using NpgsqlCommand cmd = dataSource.CreateCommand("""
            UPDATE characters
            SET zone_id = $2, pos_x = $3, pos_y = $4, pos_z = $5, last_played_at = $6
            WHERE character_id = $1
            """);
        cmd.Parameters.AddWithValue(unchecked((long)characterId));
        cmd.Parameters.AddWithValue(zoneId);
        cmd.Parameters.AddWithValue(x);
        cmd.Parameters.AddWithValue(y);
        cmd.Parameters.AddWithValue(z);
        cmd.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, DateTimeOffset.UtcNow);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateCharacterVitalsAsync(
        ulong characterId,
        int currentHp,
        int maxHp,
        int currentMp,
        int maxMp,
        CancellationToken cancellationToken)
    {
        await using NpgsqlCommand cmd = dataSource.CreateCommand("""
            UPDATE characters
            SET current_hp = $2, max_hp = $3, current_mp = $4, max_mp = $5, last_played_at = $6
            WHERE character_id = $1
            """);
        cmd.Parameters.AddWithValue(unchecked((long)characterId));
        cmd.Parameters.AddWithValue(currentHp);
        cmd.Parameters.AddWithValue(maxHp);
        cmd.Parameters.AddWithValue(currentMp);
        cmd.Parameters.AddWithValue(maxMp);
        cmd.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, DateTimeOffset.UtcNow);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateCharacterProgressionAsync(
        ulong characterId,
        int level,
        long experience,
        CancellationToken cancellationToken)
    {
        await using NpgsqlCommand cmd = dataSource.CreateCommand("""
            UPDATE characters
            SET level = $2, experience = $3, last_played_at = $4
            WHERE character_id = $1
            """);
        cmd.Parameters.AddWithValue(unchecked((long)characterId));
        cmd.Parameters.AddWithValue(Math.Max(1, level));
        cmd.Parameters.AddWithValue(Math.Max(0L, experience));
        cmd.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, DateTimeOffset.UtcNow);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpsertInventoryItemAsync(
        ulong characterId,
        int bagSlot,
        int itemTemplateId,
        int quantity,
        long itemGuid,
        CancellationToken cancellationToken)
    {
        await using NpgsqlCommand cmd = dataSource.CreateCommand("""
            INSERT INTO character_inventory (character_id, bag_slot, item_template_id, quantity, item_guid, acquired_at)
            VALUES ($1, $2, $3, $4, $5, $6)
            ON CONFLICT (character_id, bag_slot)
            DO UPDATE SET item_template_id = EXCLUDED.item_template_id,
                          quantity = EXCLUDED.quantity,
                          item_guid = EXCLUDED.item_guid
            """);
        cmd.Parameters.AddWithValue(unchecked((long)characterId));
        cmd.Parameters.AddWithValue(bagSlot);
        cmd.Parameters.AddWithValue(itemTemplateId);
        cmd.Parameters.AddWithValue(Math.Max(1, quantity));
        cmd.Parameters.AddWithValue(itemGuid);
        cmd.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, DateTimeOffset.UtcNow);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpsertEquipmentItemAsync(
        ulong characterId,
        int equipSlot,
        int itemTemplateId,
        long itemGuid,
        int enhancementLevel,
        CancellationToken cancellationToken)
    {
        await using NpgsqlCommand cmd = dataSource.CreateCommand("""
            INSERT INTO character_equipment (character_id, equip_slot, item_template_id, item_guid, enhancement_level)
            VALUES ($1, $2, $3, $4, $5)
            ON CONFLICT (character_id, equip_slot)
            DO UPDATE SET item_template_id = EXCLUDED.item_template_id,
                          item_guid = EXCLUDED.item_guid,
                          enhancement_level = EXCLUDED.enhancement_level
            """);
        cmd.Parameters.AddWithValue(unchecked((long)characterId));
        cmd.Parameters.AddWithValue(equipSlot);
        cmd.Parameters.AddWithValue(itemTemplateId);
        cmd.Parameters.AddWithValue(itemGuid);
        cmd.Parameters.AddWithValue(Math.Max(0, enhancementLevel));
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<CharacterEntity?> ReadSingleHydratedAsync(
        NpgsqlConnection conn,
        NpgsqlCommand cmd,
        CancellationToken cancellationToken)
    {
        CharacterEntity? entity = null;
        await using (NpgsqlDataReader r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                entity = ReadCharacter(r);
            }
        }

        if (entity is not null)
        {
            await PostgresGameplayStore.HydrateCharacterLoadoutAsync(conn, entity, cancellationToken).ConfigureAwait(false);
        }

        return entity;
    }

    private static CharacterEntity ReadCharacter(NpgsqlDataReader r) => new()
    {
        CharacterId = r.GetInt64(0),
        CharacterGuid = r.GetInt64(1),
        AccountId = r.GetString(2),
        WorldId = r.GetInt32(3),
        WorldCode = r.GetInt32(4),
        SlotIndex = r.GetInt32(5),
        Name = r.GetString(6),
        BodyType = r.GetInt32(7),
        AppearanceBlob = (byte[])r.GetValue(8),
        Level = r.GetInt32(9),
        Experience = r.GetInt64(10),
        ZoneId = r.GetInt32(11),
        PosX = r.GetFloat(12),
        PosY = r.GetFloat(13),
        PosZ = r.GetFloat(14),
        Yaw = r.GetInt32(15),
        CurrentHp = r.GetInt32(16),
        MaxHp = r.GetInt32(17),
        CurrentMp = r.GetInt32(18),
        MaxMp = r.GetInt32(19),
        GuildName = r.GetString(20),
        LastTransferTicket = r.GetString(21),
        CreatedAt = new DateTimeOffset(DateTime.SpecifyKind(r.GetDateTime(22), DateTimeKind.Utc)),
        LastPlayedAt = new DateTimeOffset(DateTime.SpecifyKind(r.GetDateTime(23), DateTimeKind.Utc))
    };

    private static long GenerateCharacterId(string accountId, string name, int slotIndex)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{accountId}:{name}:{slotIndex}:{DateTimeOffset.UtcNow.Ticks}"));
        uint low = BitConverter.ToUInt32(hash, 0) % 900_000_000u;
        return 100_000_000L + low;
    }

    private static long GenerateCharacterGuid(long characterId) =>
        2_892_951_727_500_000_000L + Math.Abs(characterId);
}
