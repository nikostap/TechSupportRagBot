using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;
using TechSupportRagBot.Services;

namespace TechSupportRagBot.Pages.Admin;

[Authorize]
public class SettingsModel : PageModel
{
    private readonly OllamaClient _ollama;
    private readonly SystemSettingsService _settings;
    private readonly OpenAiOptions _openAiOptions;
    private readonly DeepSeekOptions _deepSeekOptions;
    private readonly QwenOptions _qwenOptions;
    private readonly AiTunnelOptions _aiTunnelOptions;
    private readonly StorageOptions _storageOptions;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;
    private readonly ILogger<SettingsModel> _logger;

    public SettingsModel(
        OllamaClient ollama,
        SystemSettingsService settings,
        IOptions<OpenAiOptions> openAiOptions,
        IOptions<DeepSeekOptions> deepSeekOptions,
        IOptions<QwenOptions> qwenOptions,
        IOptions<AiTunnelOptions> aiTunnelOptions,
        IOptions<StorageOptions> storageOptions,
        IHttpClientFactory httpClientFactory,
        IMemoryCache cache,
        ILogger<SettingsModel> logger)
    {
        _ollama = ollama;
        _settings = settings;
        _openAiOptions = openAiOptions.Value;
        _deepSeekOptions = deepSeekOptions.Value;
        _qwenOptions = qwenOptions.Value;
        _aiTunnelOptions = aiTunnelOptions.Value;
        _storageOptions = storageOptions.Value;
        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _logger = logger;
    }

    [BindProperty]
    public SettingsInput Input { get; set; } = new();

    public EmbeddingIndexRequest? EmbeddingRequest { get; private set; }

    public IReadOnlyList<OllamaClient.OllamaModelInfo> Models { get; private set; } = Array.Empty<OllamaClient.OllamaModelInfo>();
    public IReadOnlyList<string> AiTunnelChatModels { get; private set; } = Array.Empty<string>();

    public bool HasOpenAiKey => !string.IsNullOrWhiteSpace(_openAiOptions.ApiKey);

    public bool HasDeepSeekKey => !string.IsNullOrWhiteSpace(_deepSeekOptions.ApiKey);

    public bool HasQwenKey => !string.IsNullOrWhiteSpace(_qwenOptions.ApiKey);

    public bool HasAiTunnelKey => !string.IsNullOrWhiteSpace(_aiTunnelOptions.ApiKey);

    public bool IsS3Configured =>
        !string.IsNullOrWhiteSpace(_storageOptions.S3.Bucket)
        && !string.IsNullOrWhiteSpace(_storageOptions.S3.AccessKey)
        && !string.IsNullOrWhiteSpace(_storageOptions.S3.SecretKey);

    public string? StatusMessage { get; private set; }
    [TempData]
    public string? MachineModelStatus { get; set; }
    public IReadOnlyList<string> MachineModels { get; private set; } = Array.Empty<string>();
    public int MonthlyPasswordSendDay { get; private set; } = 28;

    public async Task<IActionResult> OnPostMonthlyPasswordSendDayAsync(int monthlyPasswordSendDay)
    {
        if (monthlyPasswordSendDay is < 1 or > 31)
        {
            TempData["MonthlyPasswordDayStatus"] = UiText.T(HttpContext, "MonthlyPasswordSendDayInvalid");
            return RedirectToPage();
        }
        await _settings.SaveMonthlyPasswordSendDayAsync(monthlyPasswordSendDay, HttpContext.RequestAborted);
        TempData["MonthlyPasswordDayStatus"] = UiText.T(HttpContext, "MonthlyPasswordDaySaved");
        return RedirectToPage();
    }

    public async Task OnGetAsync()
    {
        await LoadAsync();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (!ModelState.IsValid)
        {
            await LoadAsync(fillInput: false);
            return Page();
        }

        if (Input.StorageProvider == "S3" && !IsS3Configured)
        {
            ModelState.AddModelError(nameof(Input.StorageProvider), TechSupportRagBot.Services.UiText.T(HttpContext, "S3NotConfigured"));
            await LoadAsync(fillInput: false);
            return Page();
        }

        await _settings.RequestEmbeddingIndexAsync(Input.EmbeddingProvider, Input.EmbeddingModel, HttpContext.RequestAborted);
        await _settings.SaveModelsAsync(Input.ChatProvider, Input.ChatModel, HttpContext.RequestAborted);
        await _settings.SaveNotificationsAsync(Input.UnreadEmailDelayMinutes, HttpContext.RequestAborted);
        await _settings.SaveStorageProviderAsync(Input.StorageProvider, HttpContext.RequestAborted);
        StatusMessage = TechSupportRagBot.Services.UiText.T(HttpContext, "SettingsSaved");
        await LoadAsync();
        return Page();
    }

    public async Task<IActionResult> OnPostAddMachineModelAsync(string machineModel)
    {
        var value = machineModel?.Trim();
        if (string.IsNullOrWhiteSpace(value) || value.Length > 50 || value.Any(char.IsControl))
        {
            TempData["MachineModelStatus"] = UiText.T(HttpContext, "MachineModelInvalid");
            return RedirectToPage();
        }
        var added = await _settings.AddMachineModelAsync(value, HttpContext.RequestAborted);
        TempData["MachineModelStatus"] = added
            ? UiText.T(HttpContext, "MachineModelAdded")
            : UiText.T(HttpContext, "MachineModelExists");
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostDeleteMachineModelAsync(string machineModel)
    {
        TempData["MachineModelStatus"] = !string.IsNullOrWhiteSpace(machineModel)
            && await _settings.RemoveMachineModelAsync(machineModel, HttpContext.RequestAborted)
            ? UiText.T(HttpContext, "MachineModelRemoved")
            : UiText.T(HttpContext, "MachineModelNotFound");
        return RedirectToPage();
    }

    private async Task LoadAsync(bool fillInput = true)
    {
        EmbeddingRequest = await _settings.GetEmbeddingIndexRequestAsync(HttpContext.RequestAborted);
        Models = await _ollama.ListModelsAsync(HttpContext.RequestAborted);
        AiTunnelChatModels = await LoadAiTunnelChatModelsAsync(HttpContext.RequestAborted);
        MachineModels = await _settings.GetMachineModelsAsync(HttpContext.RequestAborted);
        MonthlyPasswordSendDay = await _settings.GetMonthlyPasswordSendDayAsync(HttpContext.RequestAborted);

        if (fillInput)
        {
            Input.ChatProvider = await _settings.GetChatProviderAsync(HttpContext.RequestAborted);
            Input.EmbeddingProvider = EmbeddingRequest?.Provider ?? await _settings.GetEmbeddingProviderAsync(HttpContext.RequestAborted);
            Input.ChatModel = await _settings.GetChatModelAsync(HttpContext.RequestAborted);
            Input.EmbeddingModel = EmbeddingRequest?.Model ?? await _settings.GetEmbeddingModelAsync(HttpContext.RequestAborted);
            Input.UnreadEmailDelayMinutes = await _settings.GetUnreadEmailDelayMinutesAsync(HttpContext.RequestAborted);
            Input.StorageProvider = await _settings.GetStorageProviderAsync(HttpContext.RequestAborted);
        }
    }

    private async Task<IReadOnlyList<string>> LoadAiTunnelChatModelsAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue("AiTunnelChatModels", out IReadOnlyList<string>? cached) && cached is not null)
            return cached;

        try
        {
            using var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(5);
            using var response = await client.GetAsync(
                "https://api.aitunnel.ru/public/aitunnel/models/chat", cancellationToken);
            response.EnsureSuccessStatusCode();
            using var document = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(cancellationToken),
                cancellationToken: cancellationToken);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return Array.Empty<string>();

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "auto" };
            foreach (var model in document.RootElement.EnumerateObject())
            {
                names.Add(model.Name);
                if (model.Value.ValueKind != JsonValueKind.Object
                    || !model.Value.TryGetProperty("latest_aliases", out var aliases)
                    || aliases.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var alias in aliases.EnumerateArray())
                    if (alias.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(alias.GetString()))
                        names.Add(alias.GetString()!);
            }

            var result = names.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
            _cache.Set("AiTunnelChatModels", (IReadOnlyList<string>)result, TimeSpan.FromMinutes(30));
            return result;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogWarning(ex, "AITunnel chat model catalog could not be loaded.");
            return Array.Empty<string>();
        }
    }

    public static string FormatSize(long bytes)
    {
        if (bytes <= 0)
        {
            return "—";
        }

        string[] suffixes = ["B", "KB", "MB", "GB", "TB"];
        var value = (double)bytes;
        var index = 0;
        while (value >= 1024 && index < suffixes.Length - 1)
        {
            value /= 1024;
            index++;
        }

        return $"{value:0.##} {suffixes[index]}";
    }

    public class SettingsInput
    {
        [Required]
        public string ChatProvider { get; set; } = "Ollama";

        [Required]
        public string EmbeddingProvider { get; set; } = "Ollama";

        [Required]
        public string ChatModel { get; set; } = string.Empty;

        [Required]
        public string EmbeddingModel { get; set; } = string.Empty;

        [Range(5, 1440)]
        public int UnreadEmailDelayMinutes { get; set; } = 60;

        [Required]
        public string StorageProvider { get; set; } = "Local";
    }
}
