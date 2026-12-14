using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace LibertyCore.GmTool;

internal sealed record NearbyNpcDto(
    ulong EntityId,
    int TemplateId,
    int Hp,
    int MaxHp,
    float X,
    float Y,
    float Z,
    string AiState,
    float DistCm);

internal sealed record DevStatusDto(
    bool Connected,
    string CharName,
    int Level,
    long Experience,
    uint ZoneId,
    float X,
    float Y,
    float Z,
    int Hp,
    int MaxHp,
    int Mp,
    int MaxMp,
    int Stamina,
    int MaxStamina,
    int ActiveWeaponSlot,
    string ActiveWeaponName,
    int TutorialStep,
    bool GodMode,
    bool NoCooldown,
    bool InfiniteMp,
    bool FreezeAi,
    int InventoryCount,
    long Sollant,
    int ActiveQuestCount,
    NearbyNpcDto[]? NearbyNpcs);

internal sealed class GmApiClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _http = new()
    {
        BaseAddress = new Uri("http://127.0.0.1:11099/"),
        Timeout = TimeSpan.FromMilliseconds(1200)
    };

    public async Task<DevStatusDto?> GetStatusAsync()
    {
        try
        {
            return await _http.GetFromJsonAsync<DevStatusDto>("dev/status", JsonOptions).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    public Task<(bool Ok, string Message)> JumpTutorialAsync(int step) =>
        PostEmptyAsync($"dev/tut/{step}");

    public Task<(bool Ok, string Message)> ToggleFlagAsync(string flag) =>
        PostEmptyAsync($"dev/toggle/{flag}");

    public Task<(bool Ok, string Message)> RunActionAsync(string action) =>
        PostEmptyAsync($"dev/action/{action}");

    public Task<(bool Ok, string Message)> TeleportNamedAsync(string nameKey) =>
        PostEmptyAsync($"dev/tp/named/{Uri.EscapeDataString(nameKey)}");

    public Task<(bool Ok, string Message)> PopulateKastletonAsync() =>
        PostEmptyAsync("dev/kastleton/populate");

    public Task<(bool Ok, string Message)> PopulateBlackhowlAsync() =>
        PostEmptyAsync("dev/blackhowl/populate");

    public async Task<(bool Ok, string Message)> EquipWeaponByTypeAsync(int slot, string weaponType)
    {
        try
        {
            using HttpResponseMessage resp = await _http.PostAsJsonAsync("dev/equip/type", new { slot, weaponType }).ConfigureAwait(false);
            string text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            return (resp.IsSuccessStatusCode, ExtractMessage(text, resp.IsSuccessStatusCode ? $"Equipped {weaponType} in slot {slot}." : $"HTTP {(int)resp.StatusCode}"));
        }
        catch (Exception ex)
        {
            return (false, $"Offline: {ex.Message}");
        }
    }

    public async Task<(bool Ok, string Message)> SpawnNpcAsync(int npcId, float offsetX = 250f, bool hostile = true)
    {
        try
        {
            using HttpResponseMessage resp = await _http.PostAsJsonAsync("dev/spawn-npc", new { npcId, offsetX, hostile }).ConfigureAwait(false);
            string text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            return (resp.IsSuccessStatusCode, ExtractMessage(text, resp.IsSuccessStatusCode ? $"Spawned NPC {npcId}." : $"HTTP {(int)resp.StatusCode}"));
        }
        catch (Exception ex)
        {
            return (false, $"Offline: {ex.Message}");
        }
    }

    public async Task<(bool Ok, string Message)> TeleportAsync(float x, float y, float z)
    {
        try
        {
            using HttpResponseMessage resp = await _http.PostAsJsonAsync("dev/tp", new { x, y, z }).ConfigureAwait(false);
            string text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            return (resp.IsSuccessStatusCode, ExtractMessage(text, resp.IsSuccessStatusCode ? "Teleported." : $"HTTP {(int)resp.StatusCode}"));
        }
        catch (Exception ex)
        {
            return (false, $"Offline: {ex.Message}");
        }
    }

    private async Task<(bool Ok, string Message)> PostEmptyAsync(string path)
    {
        try
        {
            using HttpResponseMessage resp = await _http.PostAsync(path, content: null).ConfigureAwait(false);
            string text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            return (resp.IsSuccessStatusCode, ExtractMessage(text, resp.IsSuccessStatusCode ? "OK" : $"HTTP {(int)resp.StatusCode}"));
        }
        catch (Exception ex)
        {
            return (false, $"Offline: {ex.Message}");
        }
    }

    private static string ExtractMessage(string json, string fallback)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("message", out JsonElement msg))
            {
                return msg.GetString() ?? fallback;
            }

            if (doc.RootElement.TryGetProperty("error", out JsonElement err))
            {
                return err.GetString() ?? fallback;
            }

            if (doc.RootElement.TryGetProperty("flag", out JsonElement flag) &&
                doc.RootElement.TryGetProperty("value", out JsonElement val))
            {
                return $"{flag.GetString()} = {(val.GetBoolean() ? "ON" : "OFF")}";
            }
        }
        catch
        {
            // Fall back to default message.
        }

        return fallback;
    }

    public void Dispose() => _http.Dispose();
}
