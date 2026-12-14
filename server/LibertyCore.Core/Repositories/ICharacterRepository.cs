namespace LibertyCore.Shared.Persistence;

/// <summary>
/// Persistence abstraction for accounts, world directory, character lifecycle, and world state.
/// </summary>
public interface ICharacterRepository
{
    Task<AccountEntity> UpsertAccountAsync(
        string accountId,
        Guid accountGuid,
        string username,
        string? steamId,
        string authProvider,
        string? sessionToken,
        DateTimeOffset? sessionExpiresAt,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<WorldServerEntity>> ListWorldServersAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<CharacterEntity>> ListCharactersAsync(string accountId, CancellationToken cancellationToken);

    Task<bool> IsNameAvailableAsync(int worldCode, string characterName, CancellationToken cancellationToken);

    Task<CharacterEntity> CreateCharacterAsync(
        string accountId,
        int worldId,
        int worldCode,
        string characterName,
        int bodyType,
        byte[] appearanceBlob,
        CancellationToken cancellationToken);

    Task<CharacterEntity?> GetByCharacterIdAsync(ulong characterId, CancellationToken cancellationToken);

    Task<CharacterEntity?> GetByTransferTicketAsync(string transferTicket, CancellationToken cancellationToken);

    Task<CharacterEntity?> GetMostRecentAsync(string? accountId, CancellationToken cancellationToken);

    Task SetTransferTicketAsync(ulong characterId, string transferTicket, CancellationToken cancellationToken);

    Task<bool> UpdateCharacterNameAsync(ulong characterId, string newName, CancellationToken cancellationToken);

    Task UpdateCharacterPositionAsync(
        ulong characterId,
        int zoneId,
        float x,
        float y,
        float z,
        CancellationToken cancellationToken);

    Task UpdateCharacterVitalsAsync(
        ulong characterId,
        int currentHp,
        int maxHp,
        int currentMp,
        int maxMp,
        CancellationToken cancellationToken);

    Task UpdateCharacterProgressionAsync(
        ulong characterId,
        int level,
        long experience,
        CancellationToken cancellationToken) => Task.CompletedTask;

    Task UpsertInventoryItemAsync(
        ulong characterId,
        int bagSlot,
        int itemTemplateId,
        int quantity,
        long itemGuid,
        CancellationToken cancellationToken) => Task.CompletedTask;

    Task UpsertEquipmentItemAsync(
        ulong characterId,
        int equipSlot,
        int itemTemplateId,
        long itemGuid,
        int enhancementLevel,
        CancellationToken cancellationToken) => Task.CompletedTask;
}
