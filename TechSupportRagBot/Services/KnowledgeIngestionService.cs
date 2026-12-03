using Microsoft.EntityFrameworkCore;
using TechSupportRagBot.Data;
using TechSupportRagBot.Models;

namespace TechSupportRagBot.Services;

public class KnowledgeIngestionService
{
    private readonly ApplicationDbContext _db;
    private readonly SystemSettingsService _settings;
    private readonly ILogger<KnowledgeIngestionService> _logger;
    private readonly DocumentTextExtractor _extractor;
    private readonly OllamaClient _ollama;
    private readonly QdrantKnowledgeClient _qdrant;
    private readonly KnowledgeFtsService _fts;
    private readonly RagAuditLogger _audit;
    private readonly DocumentTypeDetector _typeDetector;
    private readonly DocumentEnrichmentService _enrichment;
    private readonly FileStorageService _storage;
    private readonly PreparedManualService _preparedManual;

    public KnowledgeIngestionService(
        ApplicationDbContext db,
        DocumentTextExtractor extractor,
        OllamaClient ollama,
        QdrantKnowledgeClient qdrant,
        KnowledgeFtsService fts,
        RagAuditLogger audit,
        DocumentTypeDetector typeDetector,
        DocumentEnrichmentService enrichment,
        FileStorageService storage,
        PreparedManualService preparedManual,
        SystemSettingsService settings,
        ILogger<KnowledgeIngestionService> logger)
    {
        _db = db;
        _extractor = extractor;
        _ollama = ollama;
        _qdrant = qdrant;
        _fts = fts;
        _audit = audit;
        _typeDetector = typeDetector;
        _enrichment = enrichment;
        _storage = storage;
        _preparedManual = preparedManual;
        _settings = settings;
        _logger = logger;
    }

    public async Task IndexDocumentAsync(KnowledgeDocument document, CancellationToken cancellationToken = default,
        bool componentJob = false)
    {
        var traceId = Guid.NewGuid().ToString("N");
        document.Status = "Обрабатывается";
        if (componentJob)
        {
            document.IndexStatus = DocumentIndexStates.Processing;
            document.IndexCompletedChunks = 0;
            document.IndexTotalChunks = 0;
            document.IndexErrorCode = null;
            document.IndexUpdatedAt = DateTime.UtcNow;
        }
        await _db.SaveChangesAsync(cancellationToken);

        await _audit.WriteAsync("Knowledge.DocumentIndex.Started", new
        {
            document.Id,
            document.OriginalFileName,
            document.StoredFileName,
            document.FilePath,
            document.Category,
            document.MachineId,
            document.MachineModel,
            document.AppliesToAllMachines
        }, traceId, cancellationToken);

        try
        {
            if (componentJob) await DeleteDocumentChunksAsync(document.Id, cancellationToken);
            ExtractedDocument extracted;
            DocumentEnrichmentDraft? enrichmentDraft = null;
            PreparedManual? prepared = null;
            IReadOnlyList<TextChunkInfo> chunks;
            if (!string.IsNullOrWhiteSpace(document.PreparedFilePath))
            {
                await using var preparedFile = await _storage.OpenReadAsync(
                    document.StorageProvider, document.PreparedFilePath, cancellationToken)
                    ?? throw new InvalidDataException("Prepared manual file is missing.");
                prepared = await _preparedManual.ReadAsync(preparedFile.Stream, cancellationToken);
                extracted = new ExtractedDocument { FileName = document.OriginalFileName,
                    DocumentType = DocumentType.Manual };
                chunks = PreparedManualService.ToChunks(prepared, document);
            }
            else
            {
                var localPath = await _storage.MaterializeToWorkFileAsync(
                    document.StorageProvider, document.FilePath,
                    Path.GetExtension(document.OriginalFileName), cancellationToken);
                try
                {
                    extracted = await _extractor.ExtractDocumentAsync(localPath, document.Category, cancellationToken);
                }
                finally { File.Delete(localPath); }
                extracted.DocumentType = _typeDetector.Detect(document.OriginalFileName, document.Category, extracted.FullText);
                if (!string.IsNullOrWhiteSpace(document.EnrichmentJson))
                {
                    enrichmentDraft = _enrichment.Deserialize(document.EnrichmentJson);
                    if (Enum.TryParse<DocumentType>(enrichmentDraft.DocumentType, true, out var enrichedType))
                        extracted.DocumentType = enrichedType;
                }
                var extension = Path.GetExtension(document.OriginalFileName);
                if ((extension.Equals(".xlsx", StringComparison.OrdinalIgnoreCase)
                        || extension.Equals(".xls", StringComparison.OrdinalIgnoreCase))
                    && extracted.DocumentType != DocumentType.ErrorTable)
                    extracted.DocumentType = DocumentType.Spreadsheet;
                chunks = TextChunker.SplitDetailed(extracted, document.MachineModel);
            }
            var lengths = chunks.Select(x => x.Text.Length).ToList();

            await _audit.WriteAsync("Knowledge.DocumentParsed", new
            {
                document.Id,
                document.OriginalFileName,
                detectedDocumentType = extracted.DocumentType.ToString(),
                extractedTextLength = prepared == null ? extracted.FullText.Length : chunks.Sum(x => x.Text.Length),
                extractedTextPreview = prepared == null ? Truncate(extracted.FullText, 8000) : Truncate(chunks.FirstOrDefault()?.Text ?? "", 8000),
                chunksCount = chunks.Count,
                chunksCreated = chunks.Count,
                averageChunkLength = lengths.Count > 0 ? lengths.Average() : 0,
                minChunkLength = lengths.Count > 0 ? lengths.Min() : 0,
                maxChunkLength = lengths.Count > 0 ? lengths.Max() : 0,
                pagesCount = extracted.PagesCount,
                sheetsCount = extracted.SheetsCount,
                warnings = extracted.Warnings,
                chunks = chunks.Select((chunk, index) => new
                {
                    index,
                    length = chunk.Text.Length,
                    text = chunk.Text,
                    chunk.DocumentType,
                    chunk.Title,
                    chunk.NormalizedText,
                    chunk.FileName,
                    chunk.Page,
                    chunk.SheetName,
                    chunk.RowNumber,
                    chunk.ColumnNames,
                    chunk.SectionTitle,
                    chunk.SubsectionTitle,
                    chunk.ErrorName,
                    chunk.ErrorCode,
                    chunk.Cause,
                    chunk.Solution,
                    chunk.NodeName
                })
            }, traceId, cancellationToken);

            var selectedChunks = chunks.Select((textChunk, sourceIndex) => new
            {
                textChunk,
                enrichedChunk = enrichmentDraft?.Chunks.FirstOrDefault(x => x.ChunkIndex == sourceIndex),
                preparedSection = prepared?.Sections[sourceIndex]
            }).Where(x => x.enrichedChunk?.Include != false).ToList();
            if (componentJob)
            {
                document.IndexTotalChunks = selectedChunks.Count;
                document.IndexUpdatedAt = DateTime.UtcNow;
                await _db.SaveChangesAsync(cancellationToken);
            }
            var index = 0;
            foreach (var selected in selectedChunks)
            {
                var textChunk = selected.textChunk;
                var enrichedChunk = selected.enrichedChunk;
                var preparedSection = selected.preparedSection;
                var chunk = new KnowledgeChunk
                {
                    KnowledgeDocumentId = document.Id,
                    ChunkIndex = index++,
                    Text = textChunk.Text,
                    Category = document.Category,
                    MachineId = document.MachineId,
                    MachineModel = enrichmentDraft?.MachineModel ?? textChunk.MachineModel ?? document.MachineModel,
                    SerialNumber = document.SerialNumber,
                    FileName = textChunk.FileName,
                    Page = textChunk.Page,
                    DocumentType = textChunk.DocumentType ?? extracted.DocumentType.ToString(),
                    Title = enrichedChunk?.Title ?? textChunk.Title ?? enrichmentDraft?.Title,
                    NormalizedText = textChunk.NormalizedText,
                    SectionTitle = enrichedChunk?.SectionTitle ?? textChunk.SectionTitle,
                    SubsectionTitle = enrichedChunk?.SubsectionTitle ?? textChunk.SubsectionTitle,
                    ErrorName = textChunk.ErrorName,
                    ErrorCode = textChunk.ErrorCode,
                    Cause = textChunk.Cause,
                    Solution = textChunk.Solution,
                    NodeName = enrichedChunk?.NodeName ?? textChunk.NodeName ?? enrichmentDraft?.Nodes.FirstOrDefault(),
                    SheetName = textChunk.SheetName,
                    RowNumber = textChunk.RowNumber,
                    ColumnNames = textChunk.ColumnNames,
                    ChatDate = textChunk.ChatDate,
                    Participants = textChunk.Participants,
                    Topic = textChunk.Topic,
                    SourceChat = textChunk.SourceChat,
                    Tags = JoinMetadata(preparedSection?.Keywords, preparedSection?.Tags, enrichedChunk?.Tags, enrichmentDraft?.Tags),
                    SearchQuestions = JoinMetadata(preparedSection?.Questions, enrichedChunk?.SearchQuestions),
                    Operations = JoinMetadata(preparedSection?.Operation == null ? null : [preparedSection.Operation], enrichedChunk?.Operations),
                    Source = "Document"
                };

                _db.KnowledgeChunks.Add(chunk);
                await _db.SaveChangesAsync(cancellationToken);
                await _fts.UpsertChunkAsync(chunk, cancellationToken);

                var vector = await _ollama.EmbedAsync(BuildEmbeddingText(chunk, enrichmentDraft), cancellationToken, ApiUsageCategories.Vectorization);
                var qdrantUpserted = vector != null && await _qdrant.UpsertAsync(chunk, vector, "Document", cancellationToken);
                if (componentJob && vector == null) throw new DocumentIndexException("DocumentIndexEmbeddingFailed");
                if (componentJob && !qdrantUpserted) throw new DocumentIndexException("DocumentIndexVectorFailed");
                if (qdrantUpserted)
                {
                    await _db.SaveChangesAsync(cancellationToken);
                }

                await _audit.WriteAsync("Knowledge.ChunkIndexed", new
                {
                    documentId = document.Id,
                    document.OriginalFileName,
                    chunkId = chunk.Id,
                    chunk.ChunkIndex,
                    chunk.MachineId,
                    chunk.MachineModel,
                    chunk.SerialNumber,
                    chunk.Category,
                    chunk.DocumentType,
                    chunk.Title,
                    chunk.NormalizedText,
                    chunk.FileName,
                    chunk.Page,
                    chunk.SheetName,
                    chunk.RowNumber,
                    chunk.ColumnNames,
                    chunk.SectionTitle,
                    chunk.SubsectionTitle,
                    chunk.ErrorName,
                    chunk.ErrorCode,
                    chunk.Cause,
                    chunk.Solution,
                    chunk.NodeName,
                    chunk.Participants,
                    chunk.Topic,
                    chunk.SourceChat,
                    chunk.Source,
                    chunk.QdrantPointId,
                    textLength = chunk.Text.Length,
                    text = chunk.Text,
                    embeddingCreated = vector != null,
                    embeddingSize = vector?.Length,
                    qdrantUpserted
                }, traceId, cancellationToken);
                if (componentJob)
                {
                    document.IndexCompletedChunks = index;
                    document.IndexUpdatedAt = DateTime.UtcNow;
                    await _db.SaveChangesAsync(cancellationToken);
                }
            }

            document.Status = selectedChunks.Count == 0 ? "Без текста" : "Готов";
            if (componentJob)
            {
                document.IndexStatus = selectedChunks.Count == 0 ? DocumentIndexStates.NoText : DocumentIndexStates.Ready;
                document.IndexUpdatedAt = DateTime.UtcNow;
            }
            await _audit.WriteAsync("Knowledge.DocumentIndex.Completed", new
            {
                document.Id,
                document.OriginalFileName,
                document.Status,
                chunksCount = chunks.Count
            }, traceId, cancellationToken);
        }
        catch (Exception ex)
        {
            if (componentJob && cancellationToken.IsCancellationRequested) throw;
            if (componentJob)
            {
                await DeleteDocumentChunksAsync(document.Id, cancellationToken);
                document.IndexCompletedChunks = 0;
                document.IndexStatus = DocumentIndexStates.Failed;
                document.IndexErrorCode = ex switch
                {
                    DocumentIndexException indexError => indexError.Code,
                    InvalidDataException => "DocumentIndexLimit",
                    _ => "DocumentIndexFailed"
                };
                document.IndexUpdatedAt = DateTime.UtcNow;
            }
            document.Status = "Ошибка";
            await _audit.WriteAsync("Knowledge.DocumentIndex.Failed", new
            {
                document.Id,
                document.OriginalFileName,
                error = ex.ToString()
            }, traceId, cancellationToken);
        }

        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task DeleteDocumentChunksAsync(int documentId, CancellationToken cancellationToken)
    {
        var oldChunks = await _db.KnowledgeChunks.Where(x => x.KnowledgeDocumentId == documentId)
            .ToListAsync(cancellationToken);
        if (oldChunks.Count == 0) return;
        await _qdrant.DeletePointsAsync(oldChunks.Select(x => x.QdrantPointId), cancellationToken);
        await _fts.DeleteChunksAsync(oldChunks.Select(x => x.Id), cancellationToken);
        _db.KnowledgeChunks.RemoveRange(oldChunks);
        await _db.SaveChangesAsync(cancellationToken);
        foreach (var oldChunk in oldChunks) _db.Entry(oldChunk).State = EntityState.Detached;
    }

    private sealed class DocumentIndexException(string code) : Exception
    {
        public string Code { get; } = code;
    }

    public async Task IndexResolvedAnswerAsync(ResolvedAnswer resolvedAnswer, CancellationToken cancellationToken = default)
    {
        var traceId = Guid.NewGuid().ToString("N");
        await _audit.WriteAsync("Knowledge.ResolvedAnswerIndex.Started", new
        {
            resolvedAnswer.Id,
            resolvedAnswer.TicketId,
            resolvedAnswer.MachineId,
            resolvedAnswer.Question,
            resolvedAnswer.Answer
        }, traceId, cancellationToken);

        if (string.IsNullOrWhiteSpace(resolvedAnswer.Category))
        {
            resolvedAnswer.Category = await InferCategoryAsync(
                $"{resolvedAnswer.Question}\n\n{resolvedAnswer.Answer}", cancellationToken);
        }

        var oldChunks = await _db.KnowledgeChunks.Where(x => x.ResolvedAnswerId == resolvedAnswer.Id).ToListAsync(cancellationToken);
        if (oldChunks.Count > 0)
        {
            await _qdrant.DeletePointsAsync(oldChunks.Select(x => x.QdrantPointId), cancellationToken);
            await _fts.DeleteChunksAsync(oldChunks.Select(x => x.Id), cancellationToken);
            _db.KnowledgeChunks.RemoveRange(oldChunks);
            await _db.SaveChangesAsync(cancellationToken);
        }

        var machine = await _db.Machines
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == resolvedAnswer.MachineId, cancellationToken);

        var ticket = await _db.Tickets
            .AsNoTracking()
            .Include(x => x.ClientUser)
            .Include(x => x.OperatorUser)
            .FirstOrDefaultAsync(x => x.Id == resolvedAnswer.TicketId, cancellationToken);

        var chunk = new KnowledgeChunk
        {
            KnowledgeDocumentId = null,
            ResolvedAnswerId = resolvedAnswer.Id,
            ChunkIndex = 0,
            MachineId = resolvedAnswer.MachineId,
            MachineModel = machine?.Model,
            SerialNumber = machine?.SerialNumber,
            Text = $"Вопрос: {resolvedAnswer.Question}\n\nРешение: {resolvedAnswer.Answer}",
            Category = resolvedAnswer.Category,
            NormalizedText = $"{resolvedAnswer.Question}\n{resolvedAnswer.Answer}".ToLowerInvariant(),
            Source = "ResolvedTicket",
            DocumentType = "ChatLog",
            Title = resolvedAnswer.Title ?? ticket?.Title,
            Topic = resolvedAnswer.ProblemType ?? resolvedAnswer.Title ?? ticket?.Title,
            NodeName = resolvedAnswer.NodeName,
            SearchQuestions = resolvedAnswer.AlternativeQuestions,
            SourceChat = $"Ticket #{resolvedAnswer.TicketId}",
            ChatDate = ticket?.ClosedAt?.ToString("yyyy-MM-dd") ?? ticket?.CreatedAt.ToString("yyyy-MM-dd"),
            Participants = string.Join(", ", new[]
            {
                ticket?.ClientUser?.FullName ?? ticket?.ClientUser?.UserName,
                ticket?.OperatorUser?.FullName ?? ticket?.OperatorUser?.UserName
            }.Where(x => !string.IsNullOrWhiteSpace(x))),
            Tags = string.Join(", ", new[]
            {
                "ResolvedTicket",
                machine?.Name,
                machine?.Model,
                resolvedAnswer.Category,
                resolvedAnswer.Tags
            }.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct())
        };

        _db.KnowledgeChunks.Add(chunk);
        await _db.SaveChangesAsync(cancellationToken);
        await _fts.UpsertChunkAsync(chunk, cancellationToken);

        var embeddingText = string.Join("\n", new[]
        {
            chunk.Title, chunk.NodeName, chunk.Topic, chunk.Tags, chunk.SearchQuestions, chunk.Text
        }.Where(x => !string.IsNullOrWhiteSpace(x)));
        var vector = await _ollama.EmbedAsync(embeddingText, cancellationToken, ApiUsageCategories.Vectorization);
        var qdrantUpserted = vector != null && await _qdrant.UpsertAsync(chunk, vector, "ResolvedTicket", cancellationToken);
        if (qdrantUpserted)
        {
            resolvedAnswer.QdrantPointId = chunk.QdrantPointId;
            resolvedAnswer.Status = ResolvedAnswerStatuses.Indexed;
            await _db.SaveChangesAsync(cancellationToken);
        }

        await _audit.WriteAsync("Knowledge.ResolvedAnswerIndex.Completed", new
        {
            resolvedAnswerId = resolvedAnswer.Id,
            resolvedAnswer.TicketId,
            resolvedAnswer.MachineId,
            resolvedAnswer.Category,
            chunkId = chunk.Id,
            chunk.QdrantPointId,
            chunk.Text,
            embeddingCreated = vector != null,
            embeddingSize = vector?.Length,
            qdrantUpserted
        }, traceId, cancellationToken);
    }

    public async Task DeleteDocumentAsync(int documentId, CancellationToken cancellationToken = default)
    {
        var traceId = Guid.NewGuid().ToString("N");
        var document = await _db.KnowledgeDocuments
            .Include(x => x.Chunks)
            .FirstOrDefaultAsync(x => x.Id == documentId, cancellationToken);

        if (document == null)
        {
            await _audit.WriteAsync("Knowledge.DocumentDelete.NotFound", new { documentId }, traceId, cancellationToken);
            return;
        }

        await _audit.WriteAsync("Knowledge.DocumentDelete.Started", new
        {
            document.Id,
            document.OriginalFileName,
            document.FilePath,
            chunks = document.Chunks.Select(x => new { x.Id, x.QdrantPointId })
        }, traceId, cancellationToken);

        await _qdrant.DeletePointsAsync(document.Chunks.Select(x => x.QdrantPointId), cancellationToken);
        await _fts.DeleteChunksAsync(document.Chunks.Select(x => x.Id), cancellationToken);

        await _storage.DeleteAsync(document.StorageProvider, document.PreparedFilePath, cancellationToken);
        await _storage.DeleteAsync(document.StorageProvider, document.FilePath, cancellationToken);

        _db.KnowledgeDocuments.Remove(document);
        await _db.SaveChangesAsync(cancellationToken);

        await _audit.WriteAsync("Knowledge.DocumentDelete.Completed", new
        {
            document.Id,
            document.OriginalFileName
        }, traceId, cancellationToken);
    }

    public async Task DeleteResolvedAnswerAsync(ResolvedAnswer resolvedAnswer, CancellationToken cancellationToken = default)
    {
        var traceId = Guid.NewGuid().ToString("N");
        var chunks = await _db.KnowledgeChunks
            .Where(x => x.ResolvedAnswerId == resolvedAnswer.Id
                || (!string.IsNullOrWhiteSpace(resolvedAnswer.QdrantPointId)
                    && x.QdrantPointId == resolvedAnswer.QdrantPointId))
            .ToListAsync(cancellationToken);

        await _audit.WriteAsync("Knowledge.ResolvedAnswerDelete.Started", new
        {
            resolvedAnswer.Id,
            resolvedAnswer.TicketId,
            resolvedAnswer.QdrantPointId,
            chunks = chunks.Select(x => new { x.Id, x.QdrantPointId })
        }, traceId, cancellationToken);

        await _qdrant.DeletePointsAsync(
            chunks.Select(x => x.QdrantPointId).Append(resolvedAnswer.QdrantPointId),
            cancellationToken);
        await _fts.DeleteChunksAsync(chunks.Select(x => x.Id), cancellationToken);

        _db.KnowledgeChunks.RemoveRange(chunks);
        _db.ResolvedAnswers.Remove(resolvedAnswer);
        await _db.SaveChangesAsync(cancellationToken);

        await _audit.WriteAsync("Knowledge.ResolvedAnswerDelete.Completed", new
        {
            resolvedAnswer.Id,
            resolvedAnswer.TicketId
        }, traceId, cancellationToken);
    }

    public async Task ReindexAllDocumentsAsync(CancellationToken cancellationToken = default)
    {
        var traceId = Guid.NewGuid().ToString("N");
        var documents = await _db.KnowledgeDocuments
            .Include(x => x.Chunks)
            .OrderBy(x => x.Id)
            .ToListAsync(cancellationToken);

        await _audit.WriteAsync("Knowledge.ReindexAll.Started", new
        {
            documentsCount = documents.Count,
            documents = documents.Select(x => new
            {
                x.Id,
                x.OriginalFileName,
                x.FilePath,
                chunksCount = x.Chunks.Count
            })
        }, traceId, cancellationToken);

        foreach (var document in documents)
        {
            var chunks = await _db.KnowledgeChunks
                .Where(x => x.KnowledgeDocumentId == document.Id)
                .ToListAsync(cancellationToken);

            await _qdrant.DeletePointsAsync(chunks.Select(x => x.QdrantPointId), cancellationToken);
            await _fts.DeleteChunksAsync(chunks.Select(x => x.Id), cancellationToken);
            _db.KnowledgeChunks.RemoveRange(chunks);
            await _db.SaveChangesAsync(cancellationToken);

            await IndexDocumentAsync(document, cancellationToken);
        }

        var orphanDocumentChunks = await _db.KnowledgeChunks
            .Where(x => x.Source == "Document" && x.KnowledgeDocumentId == null)
            .ToListAsync(cancellationToken);

        if (orphanDocumentChunks.Count > 0)
        {
            await _qdrant.DeletePointsAsync(orphanDocumentChunks.Select(x => x.QdrantPointId), cancellationToken);
            await _fts.DeleteChunksAsync(orphanDocumentChunks.Select(x => x.Id), cancellationToken);
            _db.KnowledgeChunks.RemoveRange(orphanDocumentChunks);
            await _db.SaveChangesAsync(cancellationToken);
        }

        await _fts.RebuildAsync(cancellationToken);
        await _audit.WriteAsync("Knowledge.ReindexAll.Completed", new
        {
            documentsCount = documents.Count
        }, traceId, cancellationToken);
    }

    public async Task EnsureVectorIndexCompatibleAsync(CancellationToken cancellationToken = default)
    {
        var current = await _settings.GetEmbeddingIndexAsync(cancellationToken);
        var probe = await _ollama.EmbedAsync("embedding dimension compatibility check", cancellationToken, ApiUsageCategories.Vectorization);
        if (probe == null) return;
        var currentSize = await _qdrant.GetCollectionVectorSizeAsync(cancellationToken);
        if (currentSize >= 0 && currentSize != probe.Length)
            await BuildEmbeddingIndexAsync(current.Provider, current.Model, cancellationToken);
    }

    public async Task<bool> BuildEmbeddingIndexAsync(string provider, string model, CancellationToken cancellationToken,
        EmbeddingIndexRequest? request = null)
    {
        var current = await _settings.GetEmbeddingIndexAsync(cancellationToken);
        var probe = await _ollama.EmbedForModelAsync("embedding dimension compatibility check", provider, model,
            cancellationToken, ApiUsageCategories.Vectorization);
        if (probe is not { Length: > 0 } || probe.Any(x => !float.IsFinite(x)) || probe.All(x => x == 0)) return false;
        var collection = $"{current.Collection.Split("--")[0]}--{Guid.NewGuid():N}";
        var created = false;
        var activated = false;
        try
        {
            created = await _qdrant.CreateCollectionAsync(collection, probe.Length, cancellationToken);
            if (!created) return false;
            var chunks = await _db.KnowledgeChunks.AsNoTracking().OrderBy(x => x.Id).ToListAsync(cancellationToken);
            foreach (var chunk in chunks)
            {
                var vector = await _ollama.EmbedForModelAsync(BuildEmbeddingText(chunk, null), provider, model,
                    cancellationToken, ApiUsageCategories.Vectorization);
                if (vector == null || vector.Length != probe.Length || vector.Any(x => !float.IsFinite(x))
                    || vector.All(x => x == 0) || !await _qdrant.UpsertAsync(chunk, vector, chunk.Source, cancellationToken, collection))
                    return false;
            }
            await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
            if (_db.Database.IsNpgsql())
                await _db.Database.ExecuteSqlRawAsync("LOCK TABLE \"KnowledgeChunks\" IN SHARE ROW EXCLUSIVE MODE", cancellationToken);
            _settings.RefreshEmbeddingIndex();
            if (await _settings.GetEmbeddingIndexAsync(cancellationToken) != current) return false;
            var saved = await _db.KnowledgeChunks.OrderBy(x => x.Id).ToListAsync(cancellationToken);
            if (!saved.Select(x => x.Id).SequenceEqual(chunks.Select(x => x.Id))) return false;
            if (request != null && !await _settings.CompleteEmbeddingIndexRequestAsync(request, success: true, cancellationToken))
                return false;
            for (var i = 0; i < saved.Count; i++) saved[i].QdrantPointId = chunks[i].QdrantPointId;
            await _settings.ActivateEmbeddingIndexAsync(new EmbeddingIndexSettings(provider, model, collection), cancellationToken);
            await transaction.CommitAsync(CancellationToken.None);
            _settings.RefreshEmbeddingIndex();
            activated = true;
            return true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not build the staged embedding index.");
            return false;
        }
        finally
        {
            if (created && !activated)
            {
                try { await _qdrant.DeleteCollectionAsync(collection, CancellationToken.None); }
                catch (Exception ex) { _logger.LogWarning(ex, "Could not remove a staging embedding index."); }
            }
        }
    }

    private async Task<string> InferCategoryAsync(string text, CancellationToken cancellationToken)
    {
        var categories = await _db.KnowledgeCategories
            .Select(x => x.Name)
            .ToListAsync(cancellationToken);

        string[] fallback =
        {
            "Решённые обращения",
            "Ошибки и коды",
            "Электрика",
            "Пневматика",
            "Обслуживание",
            "Запчасти",
            "Инструкции"
        };

        var allCategories = categories.Count > 0 ? categories : fallback.ToList();
        var lower = text.ToLowerInvariant();

        var candidates = new Dictionary<string, string[]>
        {
            ["Ошибки и коды"] = new[] { "ошиб", "код", "alarm", "авар", "сбой", "error" },
            ["Электрика"] = new[] { "элект", "датчик", "плата", "кабель", "напряж", "реле", "контактор" },
            ["Пневматика"] = new[] { "пневм", "воздух", "давлен", "цилиндр", "клапан" },
            ["Обслуживание"] = new[] { "обслуж", "смаз", "чист", "регламент", "заменить масло" },
            ["Запчасти"] = new[] { "запчаст", "деталь", "подшип", "ремень", "заказать" },
            ["Инструкции"] = new[] { "как", "инструк", "настро", "запустить", "калибр" }
        };

        foreach (var candidate in candidates)
        {
            if (allCategories.Contains(candidate.Key)
                && candidate.Value.Any(lower.Contains))
            {
                return candidate.Key;
            }
        }

        return allCategories.Contains("Решённые обращения")
            ? "Решённые обращения"
            : allCategories.First();
    }

    private static string Truncate(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        return text.Length <= maxLength ? text : text[..maxLength] + "...";
    }

    private static string BuildEmbeddingText(KnowledgeChunk chunk, DocumentEnrichmentDraft? draft)
    {
        return string.Join("\n", new[]
        {
            draft?.Title is { Length: > 0 } title ? $"Документ: {title}" : null,
            chunk.Title is { Length: > 0 } chunkTitle ? $"Раздел: {chunkTitle}" : null,
            chunk.NodeName is { Length: > 0 } node ? $"Узел: {node}" : null,
            chunk.Operations is { Length: > 0 } operations ? $"Операции: {operations}" : null,
            chunk.Tags is { Length: > 0 } tags ? $"Ключевые слова: {tags}" : null,
            chunk.SearchQuestions is { Length: > 0 } questions ? $"Возможные вопросы:\n{questions}" : null,
            chunk.Text
        }.Where(x => !string.IsNullOrWhiteSpace(x)));
    }

    private static string? JoinMetadata(params IEnumerable<string>?[] values)
    {
        var result = values
            .Where(x => x != null)
            .SelectMany(x => x!)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return result.Count == 0 ? null : string.Join("\n", result);
    }
}
