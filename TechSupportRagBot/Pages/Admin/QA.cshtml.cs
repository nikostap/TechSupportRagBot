using System.Security.Claims;
using System.Text.Json;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using TechSupportRagBot.Data;
using TechSupportRagBot.Models;
using TechSupportRagBot.Services;

namespace TechSupportRagBot.Pages.Admin;

[Authorize]
[RequestFormLimits(ValueCountLimit = 11000, Order = 900)]
public class QAModel : PageModel
{
    private const int MaxImportEntries = 900;

    private readonly ApplicationDbContext _db;
    private readonly QAService _qa;
    private readonly FileUploadValidationService _uploads;
    private readonly SystemSettingsService _settings;

    public QAModel(
        ApplicationDbContext db,
        QAService qa,
        FileUploadValidationService uploads,
        SystemSettingsService settings)
    {
        _db = db;
        _qa = qa;
        _uploads = uploads;
        _settings = settings;
    }

    [BindProperty]
    public QAInput Input { get; set; } = new();

    [BindProperty]
    public List<IFormFile> MediaFiles { get; set; } = new();

    [BindProperty]
    public List<IFormFile> EditMediaFiles { get; set; } = new();

    [BindProperty]
    public QAInput EditInput { get; set; } = new();

    [BindProperty(SupportsGet = true)]
    public int? EditId { get; set; }

    [BindProperty]
    public QAImportInput Import { get; set; } = new();

    [BindProperty]
    public List<QAInput> ConfirmEntries { get; set; } = new();

    [BindProperty(SupportsGet = true)]
    public string? StatusFilter { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? ScopeFilter { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? MachineFilter { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? SerialFilter { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? SearchQuery { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? SearchMode { get; set; } = "Keyword";

    [BindProperty(SupportsGet = true)]
    public string? SortOrder { get; set; } = "updated-desc";

    [BindProperty]
    public List<int> SelectedIds { get; set; } = new();

    private const int PageSize = 50;

    [BindProperty(SupportsGet = true)]
    public int ListPage { get; set; } = 1;

    [BindProperty(SupportsGet = true)]
    public string? GroupKey { get; set; }

    public List<QAGroup> Groups { get; private set; } = [];
    public QAGroup? SelectedGroup { get; private set; }
    public bool ShowEntries => GroupKey == "all" || SelectedGroup != null;
    public bool HasMoreEntries { get; private set; }
    public HashSet<int> IndexedEntryIds { get; private set; } = [];

    public Dictionary<string, string> ListRoute(int page, string? groupKey = null) => new()
    {
        [nameof(GroupKey)] = groupKey ?? GroupKey ?? "", [nameof(ListPage)] = page.ToString(), [nameof(ScopeFilter)] = ScopeFilter ?? "",
        [nameof(StatusFilter)] = StatusFilter ?? "", [nameof(MachineFilter)] = MachineFilter ?? "",
        [nameof(SerialFilter)] = SerialFilter ?? "", [nameof(SearchQuery)] = SearchQuery ?? "",
        [nameof(SearchMode)] = SearchMode ?? "", [nameof(SortOrder)] = SortOrder ?? ""
    };

    public sealed record QAGroup(string Model, string Serial, int Count)
    {
        public string Key { get; } = JsonSerializer.Serialize(new[] { Model, Serial });
    }

    public List<QAEntry> Entries { get; private set; } = new();

    public List<KnowledgeCategory> Categories { get; private set; } = new();

    public List<Machine> Machines { get; private set; } = new();
    public List<ComponentModel> ComponentModels { get; private set; } = new();
    public IReadOnlyList<string> MachineModelOptions { get; private set; } = Array.Empty<string>();

    public List<string> MachineFilterOptions { get; private set; } = new();

    public List<string> SerialFilterOptions { get; private set; } = new();

    public List<QAInput> PreviewEntries { get; private set; } = new();

    public List<QAAttachment> EditAttachments { get; private set; } = new();

    public string MachineHintsJson { get; private set; } = "[]";

    public string[] Statuses { get; } =
    [
        QAEntryStatuses.Draft,
        QAEntryStatuses.Verified,
        QAEntryStatuses.NeedsReview,
        QAEntryStatuses.Deprecated
    ];

    public async Task<IActionResult> OnGetGroupEntriesAsync()
    {
        ListPage = 1;
        await LoadAsync(listOnly: true);
        return Partial("_QAListPane", this);
    }

    public async Task<IActionResult> OnGetListBatchAsync()
    {
        await LoadAsync(listOnly: true);
        return Partial("_QAEntriesBatch", this);
    }

    public async Task OnGetAsync()
    {
        ListPage = 1;
        if (string.IsNullOrEmpty(GroupKey) && !string.IsNullOrWhiteSpace(SearchQuery))
        {
            GroupKey = "all";
        }
        if (ScopeFilter == "Component" && !EditId.HasValue) Input.Scope = "Component";
        await LoadAsync();
        if (EditId.HasValue)
        {
            var entry = await _db.QAEntries
                .AsNoTracking()
                .Include(x => x.Attachments)
                .FirstOrDefaultAsync(x => x.Id == EditId.Value);
            if (entry != null)
            {
                EditInput = FromEntry(entry);
                EditAttachments = entry.Attachments.OrderBy(x => x.Id).ToList();
            }
        }
    }

    public IActionResult OnGetTemplateTxt()
    {
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        var content = encoding.GetPreamble()
            .Concat(encoding.GetBytes(QAService.BuildTxtTemplate()))
            .ToArray();
        return File(content, "text/plain; charset=utf-8", "qa-template.txt");
    }

    public IActionResult OnGetTemplateDocx()
    {
        return File(QAService.BuildDocxTemplate(), "application/vnd.openxmlformats-officedocument.wordprocessingml.document", "qa-template.docx");
    }

    public async Task<IActionResult> OnPostCreateAsync(CancellationToken cancellationToken)
    {
        if (Input.Scope == "Component" && (Input.ComponentModelId == null
            || !await _db.ComponentModels.AnyAsync(x => x.Id == Input.ComponentModelId && x.IsConfirmed && !x.IsArchived, cancellationToken)))
        {
            ModelState.AddModelError(string.Empty, UiText.T(HttpContext, "QAComponentRequired"));
            await LoadAsync();
            return Page();
        }
        if (string.IsNullOrWhiteSpace(Input.Question) || string.IsNullOrWhiteSpace(Input.Answer))
        {
            ModelState.AddModelError(string.Empty, ValidationText("QAValidationQuestionAndAnswer"));
            await LoadAsync();
            return Page();
        }

        var entry = await _qa.CreateAsync(ToEntry(Input, QAEntrySources.Manual), cancellationToken);
        var savedAttachments = await _qa.AddAttachmentsAsync(entry.Id, MediaFiles, cancellationToken);
        if (MediaFiles.Any(x => x.Length > 0) && savedAttachments == 0)
        {
            ModelState.AddModelError(string.Empty, ValidationText("QAValidationMediaNotSaved"));
            await LoadAsync();
            return Page();
        }

        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostSetStatusAsync(int id, string status, CancellationToken cancellationToken)
    {
        if (!Statuses.Contains(status, StringComparer.Ordinal)
            || !await _qa.SetStatusAsync(id, status, cancellationToken))
        {
            return BadRequest();
        }

        return RedirectToPage(new { ScopeFilter, StatusFilter, MachineFilter, SerialFilter, SearchQuery, SearchMode, SortOrder, ListPage, GroupKey });
    }

    public async Task<IActionResult> OnPostPreviewMetadataAsync(CancellationToken cancellationToken)
    {
        var hadSelectedFiles = MediaFiles.Any(x => x.Length > 0);
        if (string.IsNullOrWhiteSpace(Input.Question) || string.IsNullOrWhiteSpace(Input.Answer))
        {
            ModelState.AddModelError(string.Empty, ValidationText("QAValidationMetadataQuestionAndAnswer"));
            await LoadAsync();
            return Page();
        }

        var preview = await _qa.PreviewMetadataAsync(ToEntry(Input, QAEntrySources.Manual), cancellationToken);
        Input = FromEntry(preview);
        ModelState.Clear();
        if (hadSelectedFiles)
        {
            ModelState.AddModelError(string.Empty, ValidationText("QAValidationReselectMedia"));
        }
        await LoadAsync();
        return Page();
    }

    public async Task<IActionResult> OnPostPreviewEditMetadataAsync(int id, CancellationToken cancellationToken)
    {
        EditId = id;
        var hadSelectedFiles = EditMediaFiles.Any(x => x.Length > 0);
        if (string.IsNullOrWhiteSpace(EditInput.Question) || string.IsNullOrWhiteSpace(EditInput.Answer))
        {
            ModelState.AddModelError(string.Empty, ValidationText("QAValidationMetadataQuestionAndAnswer"));
            await LoadAsync();
            return Page();
        }

        var preview = await _qa.PreviewMetadataAsync(ToEntry(EditInput, QAEntrySources.Manual), cancellationToken);
        EditInput = FromEntry(preview);
        ModelState.Clear();
        if (hadSelectedFiles)
        {
            ModelState.AddModelError(string.Empty, ValidationText("QAValidationReselectMedia"));
        }
        await LoadAsync();
        return Page();
    }

    public async Task<IActionResult> OnPostUpdateAsync(int id, CancellationToken cancellationToken)
    {
        if (EditInput.Scope == "Component" && (EditInput.ComponentModelId == null
            || !await _db.ComponentModels.AnyAsync(x => x.Id == EditInput.ComponentModelId && x.IsConfirmed && !x.IsArchived, cancellationToken)))
        {
            EditId = id;
            ModelState.AddModelError(string.Empty, UiText.T(HttpContext, "QAComponentRequired"));
            await LoadAsync();
            return Page();
        }
        if (string.IsNullOrWhiteSpace(EditInput.Question) || string.IsNullOrWhiteSpace(EditInput.Answer))
        {
            EditId = id;
            ModelState.AddModelError(string.Empty, ValidationText("QAValidationQuestionAndAnswer"));
            await LoadAsync();
            return Page();
        }

        await _qa.UpdateAsync(id, ToEntry(EditInput, string.IsNullOrWhiteSpace(EditInput.Source) ? QAEntrySources.Manual : EditInput.Source), cancellationToken);
        var savedAttachments = await _qa.AddAttachmentsAsync(id, EditMediaFiles, cancellationToken);
        if (EditMediaFiles.Any(x => x.Length > 0) && savedAttachments == 0)
        {
            EditId = id;
            ModelState.AddModelError(string.Empty, ValidationText("QAValidationMediaNotSaved"));
            await LoadAsync();
            return Page();
        }

        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostPreviewImportAsync(CancellationToken cancellationToken)
    {
        if (Import.File == null)
        {
            ModelState.AddModelError(string.Empty, ValidationText("QAValidationSelectImportFile"));
            await LoadAsync();
            return Page();
        }

        var extension = Path.GetExtension(Import.File.FileName).ToLowerInvariant();
        if (extension is not ".docx" and not ".txt")
        {
            ModelState.AddModelError(string.Empty, ValidationText("QAValidationImportFileType"));
            await LoadAsync();
            return Page();
        }

        IReadOnlyList<QAEntry> parsed;
        try
        {
            await using var upload = await _uploads.ValidateAsync(
                Import.File,
                UploadPurpose.Knowledge,
                cancellationToken);
            parsed = await _qa.PreviewImportAsync(
                upload.OriginalFileName,
                upload.Content,
                Import.AutoParse,
                cancellationToken);
        }
        catch (Exception ex) when (ex is DecoderFallbackException or InvalidOperationException or InvalidDataException)
        {
            ModelState.AddModelError(string.Empty, ValidationText("QAValidationImportUtf8"));
            await LoadAsync();
            return Page();
        }
        if (parsed.Count > MaxImportEntries)
        {
            ModelState.AddModelError(string.Empty, string.Format(ValidationText("QAImportLimit"), MaxImportEntries));
            await LoadAsync();
            return Page();
        }

        PreviewEntries = parsed.Select(FromEntry).ToList();
        if (PreviewEntries.Count == 0)
        {
            ModelState.AddModelError(string.Empty, ValidationText("QAValidationNoPairs"));
        }

        await LoadAsync();
        return Page();
    }

    public async Task<IActionResult> OnPostConfirmImportAsync(CancellationToken cancellationToken)
    {
        if (ConfirmEntries.Count > MaxImportEntries)
        {
            ModelState.AddModelError(string.Empty, string.Format(ValidationText("QAImportLimit"), MaxImportEntries));
            await LoadAsync();
            return Page();
        }

        var selected = ConfirmEntries
            .Where(x => x.ImportSelected && !string.IsNullOrWhiteSpace(x.Question) && !string.IsNullOrWhiteSpace(x.Answer))
            .Select(x => ToEntry(x, x.Source == QAEntrySources.Generated ? QAEntrySources.Generated : QAEntrySources.Import))
            .ToList();

        if (selected.Count == 0)
        {
            PreviewEntries = ConfirmEntries;
            ModelState.AddModelError(string.Empty, ValidationText("QAValidationSelectEntry"));
            await LoadAsync();
            return Page();
        }

        await _qa.ImportEntriesAsync(selected, User.FindFirstValue(ClaimTypes.NameIdentifier), QAEntrySources.Import, cancellationToken);
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostVerifyAsync(int id, CancellationToken cancellationToken)
    {
        await _qa.VerifyAsync(id, cancellationToken);
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostReindexAsync(int id, CancellationToken cancellationToken)
    {
        await _qa.ReindexAsync(id, cancellationToken);
        return RedirectToPage(ListRoute(1));
    }

    public async Task<IActionResult> OnPostGenerateMetadataAsync(int id, CancellationToken cancellationToken)
    {
        await _qa.GenerateMetadataAsync(id, cancellationToken);
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostDeleteAsync(int id, CancellationToken cancellationToken)
    {
        await _qa.DeleteAsync(id, cancellationToken);
        return RedirectToPage(ListRoute(1));
    }

    public async Task<IActionResult> OnPostBulkAsync(string bulkAction, CancellationToken cancellationToken)
    {
        var ids = SelectedIds.Distinct().ToArray();
        if (bulkAction == "verify")
        {
            foreach (var id in ids)
            {
                await _qa.VerifyAsync(id, cancellationToken);
            }
        }
        else if (bulkAction == "delete")
        {
            foreach (var id in ids)
            {
                await _qa.DeleteAsync(id, cancellationToken);
            }
        }

        return RedirectToPage(new { ScopeFilter, StatusFilter, MachineFilter, SerialFilter, SearchQuery, SearchMode, SortOrder, ListPage, GroupKey });
    }

    public async Task<IActionResult> OnPostDeleteAttachmentAsync(int id, int attachmentId, CancellationToken cancellationToken)
    {
        await _qa.DeleteAttachmentAsync(attachmentId, cancellationToken);
        return RedirectToPage(new { EditId = id });
    }

    private async Task LoadAsync(bool listOnly = false)
    {
        var query = _db.QAEntries
            .AsNoTracking();
        if (ScopeFilter == "Component") query = query.Where(x => x.Scope == "Component");
        else if (ScopeFilter == "Machine") query = query.Where(x => x.Scope != "Component");
        if (!string.IsNullOrWhiteSpace(StatusFilter))
        {
            query = query.Where(x => x.Status == StatusFilter);
        }

        if (!string.IsNullOrWhiteSpace(MachineFilter))
        {
            query = query.Where(x => x.MachineModel == MachineFilter);
        }

        if (!string.IsNullOrWhiteSpace(SerialFilter))
        {
            query = query.Where(x => x.SerialNumber == SerialFilter);
        }

        IReadOnlyList<int>? semanticIds = null;
        var search = SearchQuery?.Trim();
        if (!string.IsNullOrWhiteSpace(search))
        {
            if (string.Equals(SearchMode, "Rag", StringComparison.OrdinalIgnoreCase))
            {
                semanticIds = await _qa.SearchSimilarIdsAsync(search, MachineFilter, SerialFilter, 150, HttpContext.RequestAborted);
                query = query.Where(x => semanticIds.Contains(x.Id));
            }
            else if (_db.Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) == true)
            {
                var pattern = $"%{search}%";
                query = query.Where(x =>
                    EF.Functions.ILike(x.Question, pattern)
                    || EF.Functions.ILike(x.Answer, pattern)
                    || (x.AlternativeQuestions != null && EF.Functions.ILike(x.AlternativeQuestions, pattern))
                    || (x.Keywords != null && EF.Functions.ILike(x.Keywords, pattern))
                    || (x.NodeName != null && EF.Functions.ILike(x.NodeName, pattern)));
            }
            else
            {
                var lower = search.ToLowerInvariant();
                query = query.Where(x =>
                    x.Question.ToLower().Contains(lower)
                    || x.Answer.ToLower().Contains(lower)
                    || (x.AlternativeQuestions != null && x.AlternativeQuestions.ToLower().Contains(lower))
                    || (x.Keywords != null && x.Keywords.ToLower().Contains(lower))
                    || (x.NodeName != null && x.NodeName.ToLower().Contains(lower)));
            }
        }

        var groups = await query.GroupBy(x => new
            {
                Model = (x.MachineModel ?? "").Trim(),
                Serial = (x.SerialNumber ?? "").Trim()
            })
            .Select(group => new { group.Key.Model, group.Key.Serial, Count = group.Count() })
            .ToListAsync(HttpContext.RequestAborted);
        Groups = groups.Select(group => new QAGroup(group.Model, group.Serial, group.Count)).ToList();
        SelectedGroup = Groups.Find(group => group.Key == GroupKey);
        GroupKey = SelectedGroup?.Key ?? (GroupKey == "all" || !string.IsNullOrWhiteSpace(SearchQuery) ? "all" : null);
        if (SelectedGroup is { } selected)
        {
            query = query.Where(x => (x.MachineModel ?? "").Trim() == selected.Model
                && (x.SerialNumber ?? "").Trim() == selected.Serial);
        }
        if (ShowEntries)
        {
            query = query.Include(x => x.Attachments);
            var total = SelectedGroup?.Count ?? Groups.Sum(group => group.Count);
            var totalPages = Math.Max(1, (int)Math.Ceiling((double)total / PageSize));
            ListPage = Math.Clamp(ListPage, 1, totalPages);
            HasMoreEntries = ListPage < totalPages;
            var offset = (ListPage - 1) * PageSize;
            if (semanticIds != null)
            {
                var eligibleIds = (await query.Select(x => x.Id).ToListAsync(HttpContext.RequestAborted)).ToHashSet();
                var ids = semanticIds.Where(eligibleIds.Contains).Skip(offset).Take(PageSize).ToList();
                var byId = await query.Where(x => ids.Contains(x.Id)).ToDictionaryAsync(x => x.Id, HttpContext.RequestAborted);
                Entries = ids.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
            }
            else
            {
                var ordered = SortOrder switch
                {
                    "updated-asc" => query.OrderBy(x => x.UpdatedAt),
                    "question-asc" => query.OrderBy(x => x.Question),
                    "question-desc" => query.OrderByDescending(x => x.Question),
                    "status-asc" => query.OrderBy(x => x.Status).ThenByDescending(x => x.UpdatedAt),
                    "model-asc" => query.OrderBy(x => x.MachineModel).ThenByDescending(x => x.UpdatedAt),
                    _ => query.OrderByDescending(x => x.UpdatedAt)
                };
                Entries = await ordered.ThenBy(x => x.Id).Skip(offset).Take(PageSize).ToListAsync(HttpContext.RequestAborted);
            }
            var currentIds = Entries.Select(x => x.Id).ToList();
            IndexedEntryIds = (await _db.KnowledgeChunks.AsNoTracking()
                .Where(x => x.QAEntryId.HasValue && currentIds.Contains(x.QAEntryId.Value)
                    && x.QdrantPointId != null && x.QdrantPointId != "")
                .Select(x => x.QAEntryId!.Value).Distinct().ToListAsync(HttpContext.RequestAborted)).ToHashSet();
        }

        if (listOnly) return;

        Categories = await _db.KnowledgeCategories.AsNoTracking().OrderBy(x => x.Name).ToListAsync();
        Machines = await _db.Machines.AsNoTracking().OrderBy(x => x.Model).ThenBy(x => x.Name).ToListAsync();
        ComponentModels = await _db.ComponentModels.AsNoTracking().Where(x => x.IsConfirmed && !x.IsArchived)
            .OrderBy(x => x.Manufacturer).ThenBy(x => x.PartNumber).ToListAsync();
        MachineFilterOptions = await _db.QAEntries.AsNoTracking()
            .Where(x => x.MachineModel != null && x.MachineModel != "")
            .Select(x => x.MachineModel!)
            .Distinct()
            .OrderBy(x => x)
            .ToListAsync();
        MachineModelOptions = await _settings.GetMachineModelsAsync(HttpContext.RequestAborted);
        SerialFilterOptions = await _db.QAEntries.AsNoTracking()
            .Where(x => x.SerialNumber != null && x.SerialNumber != "")
            .Select(x => x.SerialNumber!)
            .Distinct()
            .OrderBy(x => x)
            .ToListAsync();
        if (EditId.HasValue && EditAttachments.Count == 0)
        {
            EditAttachments = await _db.QAAttachments
                .AsNoTracking()
                .Where(x => x.QAEntryId == EditId.Value)
                .OrderBy(x => x.Id)
                .ToListAsync();
        }

        MachineHintsJson = JsonSerializer.Serialize(Machines.Select(x => new
        {
            x.Id,
            x.Name,
            x.Model,
            x.SerialNumber
        }), new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    }

    private string ValidationText(string key) => UiText.T(HttpContext, key);

    private QAEntry ToEntry(QAInput input, string source)
    {
        return new QAEntry
        {
            Question = input.Question.Trim(),
            Answer = input.Answer.Trim(),
            AlternativeQuestions = input.AlternativeQuestions,
            Keywords = input.Keywords,
            Category = input.Category,
            MachineModel = input.MachineModel,
            SerialNumber = input.SerialNumber,
            NodeName = input.NodeName,
            Scope = input.Scope,
            ComponentModelId = input.ComponentModelId,
            ProblemType = input.ProblemType,
            Status = QAEntryStatuses.NeedsReview,
            Source = source,
            CreatedBy = User.FindFirstValue(ClaimTypes.NameIdentifier)
        };
    }

    private static QAInput FromEntry(QAEntry entry)
    {
        return new QAInput
        {
            ImportSelected = true,
            Question = entry.Question,
            Answer = entry.Answer,
            AlternativeQuestions = entry.AlternativeQuestions,
            Keywords = entry.Keywords,
            Category = entry.Category,
            MachineModel = entry.MachineModel,
            SerialNumber = entry.SerialNumber,
            NodeName = entry.NodeName,
            Scope = entry.Scope,
            ComponentModelId = entry.ComponentModelId,
            ProblemType = entry.ProblemType,
            Status = string.IsNullOrWhiteSpace(entry.Status) ? QAEntryStatuses.NeedsReview : entry.Status,
            Source = string.IsNullOrWhiteSpace(entry.Source) ? QAEntrySources.Import : entry.Source
        };
    }

    public class QAInput
    {
        public bool ImportSelected { get; set; }

        public string Question { get; set; } = string.Empty;

        public string Answer { get; set; } = string.Empty;

        public string? AlternativeQuestions { get; set; }

        public string? Keywords { get; set; }

        public string? MachineModel { get; set; }

        public string? SerialNumber { get; set; }

        public string? NodeName { get; set; }

        public string Scope { get; set; } = "Machine";

        public int? ComponentModelId { get; set; }

        public string? Category { get; set; }

        public string? ProblemType { get; set; }

        public string Status { get; set; } = QAEntryStatuses.NeedsReview;

        public string Source { get; set; } = QAEntrySources.Import;
    }

    public class QAImportInput
    {
        public IFormFile? File { get; set; }

        public bool AutoParse { get; set; }
    }
}
