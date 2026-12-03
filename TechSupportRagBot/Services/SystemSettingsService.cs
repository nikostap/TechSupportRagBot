using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TechSupportRagBot.Data;
using TechSupportRagBot.Models;

namespace TechSupportRagBot.Services;

public class SystemSettingsService
{
    private static readonly string[] DefaultMachineModels =
        ["L", "M", "S", "PS", "CL", "EVO", "PRO", "PM", "PB", "CS2", "CF", "ALF", "MS"];
    private readonly ApplicationDbContext _db;
    private readonly RagOptions _ragOptions;
    private readonly StorageOptions _storageOptions;

    public SystemSettingsService(
        ApplicationDbContext db,
        IOptions<RagOptions> ragOptions,
        IOptions<StorageOptions> storageOptions)
    {
        _db = db;
        _ragOptions = ragOptions.Value;
        _storageOptions = storageOptions.Value;
    }

    public async Task<string> GetChatModelAsync(CancellationToken cancellationToken = default)
    {
        return await GetValueAsync(SystemSettingKeys.OllamaChatModel, _ragOptions.ChatModel, cancellationToken);
    }

    public async Task<string> GetChatProviderAsync(CancellationToken cancellationToken = default)
    {
        return await GetValueAsync(SystemSettingKeys.RagChatProvider, _ragOptions.ChatProvider, cancellationToken);
    }

    private Task<EmbeddingIndexSettings>? _embeddingIndex;
    private const string ActiveEmbeddingIndexKey = "Rag.ActiveEmbeddingIndex";

    public Task<EmbeddingIndexSettings> GetEmbeddingIndexAsync(CancellationToken cancellationToken = default) =>
        _embeddingIndex ??= LoadEmbeddingIndexAsync(cancellationToken);

    private async Task<EmbeddingIndexSettings> LoadEmbeddingIndexAsync(CancellationToken cancellationToken)
    {
        var raw = await GetValueAsync(ActiveEmbeddingIndexKey, "", cancellationToken);
        if (!string.IsNullOrWhiteSpace(raw))
            return JsonSerializer.Deserialize<EmbeddingIndexSettings>(raw)!;
        var provider = await GetValueAsync(SystemSettingKeys.RagEmbeddingProvider, _ragOptions.EmbeddingProvider, cancellationToken);
        var model = await GetValueAsync(SystemSettingKeys.OllamaEmbeddingModel, _ragOptions.EmbeddingModel, cancellationToken);
        return new EmbeddingIndexSettings(provider, model, _ragOptions.CollectionName);
    }

    public async Task<string> GetEmbeddingProviderAsync(CancellationToken cancellationToken = default) =>
        (await GetEmbeddingIndexAsync(cancellationToken)).Provider;

    public async Task<string> GetEmbeddingModelAsync(CancellationToken cancellationToken = default) =>
        (await GetEmbeddingIndexAsync(cancellationToken)).Model;

    public async Task SaveModelsAsync(string chatProvider, string chatModel, CancellationToken cancellationToken)
    {
        await SetValueAsync(SystemSettingKeys.RagChatProvider, NormalizeProvider(chatProvider), cancellationToken);
        await SetValueAsync(SystemSettingKeys.OllamaChatModel, chatModel, cancellationToken);
        await _db.SaveChangesAsync(cancellationToken);
    }

    internal async Task ActivateEmbeddingIndexAsync(EmbeddingIndexSettings index, CancellationToken cancellationToken)
    {
        index = index with { Provider = NormalizeProvider(index.Provider) };
        await SetValueAsync(ActiveEmbeddingIndexKey, JsonSerializer.Serialize(index), cancellationToken);
        await SetValueAsync(SystemSettingKeys.RagEmbeddingProvider, index.Provider, cancellationToken);
        await SetValueAsync(SystemSettingKeys.OllamaEmbeddingModel, index.Model, cancellationToken);
        await _db.SaveChangesAsync(cancellationToken);
    }

    internal void RefreshEmbeddingIndex() => _embeddingIndex = null;

    private const string EmbeddingIndexRequestKey = "Rag.EmbeddingIndexRequest";

    public async Task<EmbeddingIndexRequest?> GetEmbeddingIndexRequestAsync(CancellationToken cancellationToken)
    {
        var raw = await GetValueAsync(EmbeddingIndexRequestKey, "", cancellationToken);
        return string.IsNullOrWhiteSpace(raw) ? null : JsonSerializer.Deserialize<EmbeddingIndexRequest>(raw);
    }

    public async Task RequestEmbeddingIndexAsync(string provider, string model, CancellationToken cancellationToken)
    {
        var current = await GetEmbeddingIndexAsync(cancellationToken);
        var pending = await GetEmbeddingIndexRequestAsync(cancellationToken);
        provider = NormalizeProvider(provider);
        if (current.Provider == provider && current.Model == model)
        {
            if (pending == null) return;
            await CompleteEmbeddingIndexRequestAsync(pending, success: true, cancellationToken);
            return;
        }
        if (pending is { Failed: false } && pending.Provider == provider && pending.Model == model) return;
        await SetValueAsync(EmbeddingIndexRequestKey,
            JsonSerializer.Serialize(new EmbeddingIndexRequest(Guid.NewGuid(), provider, model)), cancellationToken);
        await _db.SaveChangesAsync(cancellationToken);
    }

    internal async Task<bool> CompleteEmbeddingIndexRequestAsync(EmbeddingIndexRequest request, bool success,
        CancellationToken cancellationToken)
    {
        var before = JsonSerializer.Serialize(request);
        var after = success ? "" : JsonSerializer.Serialize(request with { Failed = true });
        return await _db.SystemSettings.Where(x => x.Key == EmbeddingIndexRequestKey && x.Value == before)
            .ExecuteUpdateAsync(change => change.SetProperty(x => x.Value, after)
                .SetProperty(x => x.UpdatedAt, DateTime.UtcNow), cancellationToken) == 1;
    }

    public async Task<int> GetUnreadEmailDelayMinutesAsync(CancellationToken cancellationToken = default)
    {
        var raw = await GetValueAsync(SystemSettingKeys.UnreadEmailDelayMinutes, "60", cancellationToken);
        return int.TryParse(raw, out var minutes) ? Math.Clamp(minutes, 5, 1440) : 60;
    }

    public async Task SaveNotificationsAsync(int unreadEmailDelayMinutes, CancellationToken cancellationToken = default)
    {
        await SetValueAsync(SystemSettingKeys.UnreadEmailDelayMinutes, Math.Clamp(unreadEmailDelayMinutes, 5, 1440).ToString(), cancellationToken);
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task<int> GetMonthlyPasswordSendDayAsync(CancellationToken cancellationToken = default)
    {
        var raw = await GetValueAsync(SystemSettingKeys.MonthlyPasswordSendDay, "28", cancellationToken);
        return int.TryParse(raw, out var day) && day is >= 1 and <= 31 ? day : 28;
    }

    public async Task SaveMonthlyPasswordSendDayAsync(int day, CancellationToken cancellationToken = default)
    {
        if (day is < 1 or > 31) throw new ArgumentOutOfRangeException(nameof(day));
        await SetValueAsync(SystemSettingKeys.MonthlyPasswordSendDay, day.ToString(), cancellationToken);
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task<string> GetStorageProviderAsync(CancellationToken cancellationToken = default)
    {
        var fallback = NormalizeStorageProvider(_storageOptions.Provider);
        return NormalizeStorageProvider(await GetValueAsync(SystemSettingKeys.StorageProvider, fallback, cancellationToken));
    }

    public async Task SaveStorageProviderAsync(string provider, CancellationToken cancellationToken = default)
    {
        await SetValueAsync(SystemSettingKeys.StorageProvider, NormalizeStorageProvider(provider), cancellationToken);
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<string>> GetMachineModelsAsync(CancellationToken cancellationToken = default)
    {
        var raw = await _db.SystemSettings.AsNoTracking()
            .Where(x => x.Key == SystemSettingKeys.MachineModels)
            .Select(x => x.Value)
            .FirstOrDefaultAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(raw))
            return DefaultMachineModels.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();

        try
        {
            return (JsonSerializer.Deserialize<string[]>(raw) ?? [])
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (JsonException)
        {
            return DefaultMachineModels.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }

    public async Task<bool> AddMachineModelAsync(string model, CancellationToken cancellationToken = default)
    {
        var models = (await GetMachineModelsAsync(cancellationToken)).ToList();
        var value = model.Trim();
        if (models.Contains(value, StringComparer.OrdinalIgnoreCase)) return false;
        var ids = (await GetMonthlyPasswordModelIdsAsync(cancellationToken))
            .ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
        if (ids.Values.Max() >= 99) return false;
        ids[value] = ids.Values.Max() + 1;
        models.Add(value);
        await SetValueAsync(SystemSettingKeys.MachineModels, JsonSerializer.Serialize(models), cancellationToken);
        await SetValueAsync(SystemSettingKeys.MonthlyPasswordModelIds, JsonSerializer.Serialize(ids), cancellationToken);
        await _db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<IReadOnlyDictionary<string, int>> GetMonthlyPasswordModelIdsAsync(CancellationToken cancellationToken = default)
    {
        var raw = await _db.SystemSettings.AsNoTracking()
            .Where(x => x.Key == SystemSettingKeys.MonthlyPasswordModelIds)
            .Select(x => x.Value).FirstOrDefaultAsync(cancellationToken);
        var ids = MonthlyPasswordGenerator.DefaultModels.ToDictionary(x => x.Code, x => x.Id,
            StringComparer.OrdinalIgnoreCase);
        ids["MS"] = 12;
        try
        {
            foreach (var (code, id) in JsonSerializer.Deserialize<Dictionary<string, int>>(raw ?? "{}") ?? [])
                ids[code] = id;
        }
        catch (JsonException) { }
        foreach (var model in await GetMachineModelsAsync(cancellationToken))
            if (!ids.ContainsKey(model)) ids[model] = ids.Values.Max() + 1;
        return ids;
    }

    public async Task<bool> RemoveMachineModelAsync(string model, CancellationToken cancellationToken = default)
    {
        var models = (await GetMachineModelsAsync(cancellationToken)).ToList();
        if (models.RemoveAll(x => string.Equals(x, model.Trim(), StringComparison.OrdinalIgnoreCase)) == 0)
            return false;

        await SetValueAsync(SystemSettingKeys.MachineModels, JsonSerializer.Serialize(models), cancellationToken);
        await _db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task SeedDefaultsAsync(CancellationToken cancellationToken = default)
    {
        if (!await _db.SystemSettings.AnyAsync(x => x.Key == SystemSettingKeys.RagChatProvider, cancellationToken))
        {
            _db.SystemSettings.Add(new SystemSetting { Key = SystemSettingKeys.RagChatProvider, Value = NormalizeProvider(_ragOptions.ChatProvider) });
        }

        if (!await _db.SystemSettings.AnyAsync(x => x.Key == SystemSettingKeys.RagEmbeddingProvider, cancellationToken))
        {
            _db.SystemSettings.Add(new SystemSetting { Key = SystemSettingKeys.RagEmbeddingProvider, Value = NormalizeProvider(_ragOptions.EmbeddingProvider) });
        }

        if (!await _db.SystemSettings.AnyAsync(x => x.Key == SystemSettingKeys.OllamaChatModel, cancellationToken))
        {
            _db.SystemSettings.Add(new SystemSetting { Key = SystemSettingKeys.OllamaChatModel, Value = _ragOptions.ChatModel });
        }

        if (!await _db.SystemSettings.AnyAsync(x => x.Key == SystemSettingKeys.OllamaEmbeddingModel, cancellationToken))
        {
            _db.SystemSettings.Add(new SystemSetting { Key = SystemSettingKeys.OllamaEmbeddingModel, Value = _ragOptions.EmbeddingModel });
        }

        if (!await _db.SystemSettings.AnyAsync(x => x.Key == SystemSettingKeys.UnreadEmailDelayMinutes, cancellationToken))
        {
            _db.SystemSettings.Add(new SystemSetting { Key = SystemSettingKeys.UnreadEmailDelayMinutes, Value = "60" });
        }

        if (!await _db.SystemSettings.AnyAsync(x => x.Key == SystemSettingKeys.StorageProvider, cancellationToken))
        {
            _db.SystemSettings.Add(new SystemSetting
            {
                Key = SystemSettingKeys.StorageProvider,
                Value = NormalizeStorageProvider(_storageOptions.Provider)
            });
        }

        await _db.SaveChangesAsync(cancellationToken);
    }

    private static string NormalizeProvider(string provider)
    {
        if (provider.Equals("OpenAI", StringComparison.OrdinalIgnoreCase))
        {
            return "OpenAI";
        }

        if (provider.Equals("DeepSeek", StringComparison.OrdinalIgnoreCase))
        {
            return "DeepSeek";
        }

        if (provider.Equals("Qwen", StringComparison.OrdinalIgnoreCase))
        {
            return "Qwen";
        }

        if (provider.Equals("AiTunnel", StringComparison.OrdinalIgnoreCase))
        {
            return "AiTunnel";
        }

        return "Ollama";
    }

    private static string NormalizeStorageProvider(string? provider) =>
        string.Equals(provider, "S3", StringComparison.OrdinalIgnoreCase) ? "S3" : "Local";

    private async Task<string> GetValueAsync(string key, string fallback, CancellationToken cancellationToken)
    {
        var value = await _db.SystemSettings
            .Where(x => x.Key == key)
            .Select(x => x.Value)
            .FirstOrDefaultAsync(cancellationToken);

        return string.IsNullOrWhiteSpace(value) ? fallback : value;
    }

    private async Task SetValueAsync(string key, string value, CancellationToken cancellationToken)
    {
        var setting = await _db.SystemSettings.FirstOrDefaultAsync(x => x.Key == key, cancellationToken);
        if (setting == null)
        {
            _db.SystemSettings.Add(new SystemSetting
            {
                Key = key,
                Value = value.Trim(),
                UpdatedAt = DateTime.UtcNow
            });
            return;
        }

        setting.Value = value.Trim();
        setting.UpdatedAt = DateTime.UtcNow;
    }
}

public sealed record EmbeddingIndexSettings(string Provider, string Model, string Collection);

public sealed record EmbeddingIndexRequest(Guid Id, string Provider, string Model, bool Failed = false);
