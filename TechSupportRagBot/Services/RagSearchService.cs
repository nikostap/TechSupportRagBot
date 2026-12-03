using System.Data;
using System.Data.Common;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using TechSupportRagBot.Data;
using TechSupportRagBot.Models;

namespace TechSupportRagBot.Services;

public class RagSearchService : IRagSearchService
{
    private const int RrfK = 60;
    private static readonly Regex TermRegex = new(@"[\p{L}\p{N}-]{3,}|(?<!\d)\d{2}(?!\d)", RegexOptions.Compiled);

    private readonly ApplicationDbContext _db;
    private readonly OllamaClient _ollama;
    private readonly QdrantKnowledgeClient _qdrant;
    private readonly ILogger<RagSearchService> _logger;
    private readonly RagAuditLogger _audit;
    private readonly ComponentCatalogService _components;

    public RagSearchService(
        ApplicationDbContext db,
        OllamaClient ollama,
        QdrantKnowledgeClient qdrant,
        ILogger<RagSearchService> logger,
        RagAuditLogger audit,
        ComponentCatalogService components)
    {
        _db = db;
        _ollama = ollama;
        _qdrant = qdrant;
        _logger = logger;
        _audit = audit;
        _components = components;
    }

    public async Task<RagSearchResult> SearchFirstQuestionAsync(
        RagSearchRequest request, CancellationToken cancellationToken = default)
    {
        await CompleteMachineDataAsync(request, cancellationToken);
        var (vector, failedEmbeddingAttempts) = await BotDependencyRetry.RunAsync(async token =>
        {
            var embedding = await _ollama.EmbedAsync(request.Question, token, ApiUsageCategories.RagSearch);
            return embedding is { Length: > 0 } ? embedding : null;
        }, TimeSpan.FromSeconds(10), cancellationToken);
        if (vector is null)
            return new RagSearchResult
            {
                TraceId = request.TraceId, IsTemporarilyUnavailable = true, ShouldCallOperator = true,
                FailedEmbeddingAttempts = failedEmbeddingAttempts, Warning = "Embedding unavailable"
            };

        var allowedComponents = await ResolveAllowedComponentsAsync(request, cancellationToken);
        var documents = await _db.KnowledgeDocuments.AsNoTracking().Include(x => x.Targets)
            .Include(x => x.Machine).ToListAsync(cancellationToken);
        var documentIds = documents.Where(x => DocumentExclusionReason(x, request, allowedComponents) == null
                && MatchesMachine(request, x, x.MachineId, x.MachineModel ?? x.Machine?.Model,
                    x.SerialNumber ?? x.Machine?.SerialNumber, documentType: null))
            .Select(x => x.Id).ToArray();
        request.DenseTopK = 200;
        var (vectorHits, failedVectorSearchAttempts) = await BotDependencyRetry.RunAsync(
            token => _qdrant.TryDenseSearchAsync(vector, request, token, documentIds),
            TimeSpan.FromSeconds(6), cancellationToken);
        if (vectorHits is null)
            return new RagSearchResult
            {
                TraceId = request.TraceId, IsTemporarilyUnavailable = true, ShouldCallOperator = true,
                FailedEmbeddingAttempts = failedEmbeddingAttempts, FailedVectorSearchAttempts = failedVectorSearchAttempts,
                Warning = "Vector search unavailable",
                Debug = new RagSearchDebugInfo { ApplicableDocumentIds = documentIds }
            };
        var hits = vectorHits.Select(hit => new SearchHit(hit.ChunkId, hit.Score, 0, 0, hit.Score))
            .ToList();
        var candidates = await LoadCandidatesAsync(hits, request, cancellationToken, allowedComponents);
        var allowedDocuments = documentIds.ToHashSet();
        var selected = candidates.Where(chunk => chunk.QAEntryId.HasValue
                || chunk.DocumentId is int id && allowedDocuments.Contains(id) && chunk.SourceType != "ResolvedTicket")
            .OrderByDescending(chunk => chunk.DenseScore)
            .DistinctBy(chunk => (chunk.QAEntryId, chunk.QAEntryId.HasValue ? 0 : chunk.ChunkId))
            .Take(5).ToList();
        foreach (var chunk in selected) chunk.RerankScore = chunk.DenseScore;
        return new RagSearchResult
        {
            TraceId = request.TraceId,
            Chunks = selected,
            FailedEmbeddingAttempts = failedEmbeddingAttempts,
            FailedVectorSearchAttempts = failedVectorSearchAttempts,
            Confidence = selected.Count > 0 ? selected[0].DenseScore : 0,
            Warning = vectorHits.Count == 0 ? "No vector hits" : null,
            Debug = new RagSearchDebugInfo
            {
                Query = request.Question,
                NormalizedQuery = request.Question,
                QueryIntent = "FirstQuestionVector",
                ApplicableDocumentIds = documentIds,
                VectorHits = vectorHits.Select((hit, index) => new RagSearchDebugHit
                {
                    ChunkId = hit.ChunkId, Rank = index + 1, DenseScore = hit.Score
                }).ToList()
            }
        };
    }

    public async Task<RagSearchResult> SearchAsync(RagSearchRequest request, CancellationToken cancellationToken = default)
    {
        var originalQuestion = request.Question;
        request.Question = NormalizeQuestion(request.Question);
        var queryIntent = DetectQueryIntent(request.Question);
        await CompleteMachineDataAsync(request, cancellationToken);
        var positionMatches = await ResolvePositionMatchesAsync(request, cancellationToken);
        var positionContext = positionMatches.Select(item => new ResolvedPositionMatch(
            item.Position.Key, item.Position.Name,
            string.Join(" ", new[] { item.Component.Manufacturer, item.Component.Series, item.Component.PartNumber }
                .Where(value => !string.IsNullOrWhiteSpace(value))))).ToList();

        await _audit.WriteAsync("Rag.Search.Started", new
        {
            request.MachineId,
            request.MachineModel,
            request.SerialNumber,
            request.Category,
            request.DenseTopK,
            request.KeywordTopK,
            request.FinalTopK,
            QueryIntent = queryIntent.ToString(),
            originalQuestion,
            normalizedQuestion = request.Question
        }, request.TraceId, cancellationToken);

        IReadOnlyList<QdrantDenseSearchHit> vectorHits = Array.Empty<QdrantDenseSearchHit>();
        IReadOnlyList<SearchHit> keywordHits = Array.Empty<SearchHit>();
        IReadOnlyList<SearchHit> positionHits = Array.Empty<SearchHit>();
        if (positionMatches.Count > 0)
        {
            positionHits = await PositionDocumentHitsAsync(positionMatches, request, cancellationToken);
        }
        else
        {
            var vector = await _ollama.EmbedAsync(request.Question, cancellationToken, ApiUsageCategories.RagSearch);
            if (vector == null)
            {
                await _audit.WriteAsync("Rag.Embedding.Failed", new
                {
                    request.MachineId,
                    request.Question
                }, request.TraceId, cancellationToken);

                return new RagSearchResult
                {
                    TraceId = request.TraceId,
                    Chunks = Array.Empty<RagChunkCandidate>(),
                    ShouldCallOperator = true,
                    Confidence = 0,
                    Warning = "Не удалось получить embedding для вопроса.",
                    MatchedPositions = positionContext,
                    Debug = CreateDebugInfo(originalQuestion, request.Question, queryIntent)
                };
            }

            await _audit.WriteAsync("Rag.Embedding.Created", new
            {
                request.MachineId,
                vectorSize = vector.Length,
                request.Question
            }, request.TraceId, cancellationToken);

            var denseRequest = new RagSearchRequest
            {
                TraceId = request.TraceId,
                Question = request.Question,
                MachineId = request.MachineId,
                MachineModel = request.MachineModel,
                SerialNumber = request.SerialNumber,
                Category = request.Category,
                DenseTopK = Math.Max(50, request.DenseTopK),
                KeywordTopK = Math.Max(50, request.KeywordTopK),
                FinalTopK = request.FinalTopK
            };
            vectorHits = await _qdrant.DenseSearchAsync(vector, denseRequest, cancellationToken);
            keywordHits = await KeywordSearchAsync(request, cancellationToken);
        }

        var mergedHits = (positionMatches.Count > 0
                ? positionHits
                : ReciprocalRankFusion(vectorHits, keywordHits))
            .Take(50)
            .ToList();

        await _audit.WriteAsync("Rag.Search.RawResults", new
        {
            request.MachineId,
            vectorHits = vectorHits.Select((hit, rank) => new { rank = rank + 1, hit.ChunkId, hit.Score }),
            keywordHits = keywordHits.Select((hit, rank) => new { rank = rank + 1, hit.ChunkId, hit.KeywordScore }),
            mergedHits = mergedHits.Select((hit, rank) => new { rank = rank + 1, hit.ChunkId, hit.DenseScore, hit.KeywordScore, hit.RrfScore })
        }, request.TraceId, cancellationToken);

        if (mergedHits.Count == 0)
        {
            return new RagSearchResult
            {
                TraceId = request.TraceId,
                Chunks = Array.Empty<RagChunkCandidate>(),
                ShouldCallOperator = true,
                Confidence = 0,
                Warning = "Контекст не найден в Qdrant и BM25.",
                MatchedPositions = positionContext,
                Debug = CreateDebugInfo(originalQuestion, request.Question, queryIntent, vectorHits, keywordHits, mergedHits)
            };
        }

        var candidates = await LoadCandidatesAsync(mergedHits, request, cancellationToken);
        var reranked = Rerank(candidates, request.Question, queryIntent);
        await _audit.WriteAsync("Rag.Rerank.Completed", new
        {
            request.MachineId,
            request.Question,
            QueryIntent = queryIntent.ToString(),
            ranking = reranked.Select((chunk, rank) => new
            {
                rank = rank + 1,
                chunk.ChunkId,
                chunk.DocumentId,
                chunk.QAEntryId,
                chunk.QAStatus,
                chunk.DocumentType,
                chunk.DocumentName,
                chunk.FileName,
                chunk.Title,
                chunk.SectionTitle,
                chunk.ErrorName,
                chunk.DenseScore,
                chunk.KeywordScore,
                chunk.RrfScore,
                chunk.RerankScore,
                chunk.RetrievalReason
            })
        }, request.TraceId, cancellationToken);

        var finalTopK = Math.Clamp(request.FinalTopK, 5, 8);
        var contextSelection = SelectContextChunks(reranked, queryIntent, finalTopK);

        await _audit.WriteAsync("Rag.ContextCandidates", new
        {
            request.MachineId,
            request.Question,
            QueryIntent = queryIntent.ToString(),
            groups = contextSelection.ContextCandidates
        }, request.TraceId, cancellationToken);

        await _audit.WriteAsync("Rag.SelectedContext", new
        {
            request.MachineId,
            request.Question,
            QueryIntent = queryIntent.ToString(),
            chunks = contextSelection.Selected.Select((chunk, rank) => new
            {
                rank = rank + 1,
                chunk.ChunkId,
                chunk.DocumentId,
                chunk.QAEntryId,
                chunk.QAStatus,
                chunk.DocumentType,
                chunk.DocumentName,
                chunk.FileName,
                chunk.SectionTitle,
                chunk.Title,
                chunk.RerankScore,
                chunk.RetrievalReason
            })
        }, request.TraceId, cancellationToken);

        await _audit.WriteAsync("Rag.RejectedContext", new
        {
            request.MachineId,
            request.Question,
            QueryIntent = queryIntent.ToString(),
            chunks = contextSelection.Rejected
        }, request.TraceId, cancellationToken);

        var chunks = contextSelection.Selected;
        var confidence = CalculateConfidence(chunks);
        var shouldCallOperator = chunks.Count == 0 || confidence < 0.12;

        _logger.LogInformation(
            "RAG search completed. VectorHits={VectorHits}, KeywordHits={KeywordHits}, Candidates={Candidates}, Returned={Returned}, Confidence={Confidence:F3}",
            vectorHits.Count,
            keywordHits.Count,
            candidates.Count,
            chunks.Count,
            confidence);

        await _audit.WriteAsync("Rag.Search.Completed", new
        {
            request.MachineId,
            request.Question,
            QueryIntent = queryIntent.ToString(),
            vectorHitsCount = vectorHits.Count,
            keywordHitsCount = keywordHits.Count,
            mergedHitsCount = mergedHits.Count,
            candidatesCount = candidates.Count,
            returnedCount = chunks.Count,
            confidence,
            shouldCallOperator,
            chunks = chunks.Select((chunk, rank) => new
            {
                rank = rank + 1,
                chunk.ChunkId,
                chunk.DocumentId,
                chunk.QAEntryId,
                chunk.QAStatus,
                chunk.DocumentType,
                chunk.Title,
                chunk.FileName,
                chunk.Page,
                chunk.SheetName,
                chunk.RowNumber,
                chunk.SectionTitle,
                chunk.SubsectionTitle,
                chunk.ErrorCode,
                chunk.ErrorName,
                chunk.Cause,
                chunk.Solution,
                chunk.NodeName,
                chunk.DenseScore,
                chunk.KeywordScore,
                chunk.RrfScore,
                chunk.RerankScore,
                chunk.RetrievalReason,
                chunk.Text
            })
        }, request.TraceId, cancellationToken);

        return new RagSearchResult
        {
            TraceId = request.TraceId,
            Chunks = chunks,
            Confidence = confidence,
            ShouldCallOperator = shouldCallOperator,
            Warning = shouldCallOperator ? "Контекст найден, но уверенность поиска низкая." : null,
            MatchedPositions = positionContext,
            Debug = CreateDebugInfo(originalQuestion, request.Question, queryIntent, vectorHits, keywordHits, mergedHits, reranked)
        };
    }

    public string BuildContextForLlm(RagSearchResult result)
    {
        if (result.Chunks.Count == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        foreach (var position in result.MatchedPositions)
            builder.AppendLine($"Позиция станка {position.Key}: {position.Name}. Установленная модель: {position.ComponentModel}.");
        foreach (var chunk in result.Chunks)
        {
            builder.AppendLine($"[ChunkId: {chunk.ChunkId}; QAId: {chunk.QAEntryId?.ToString() ?? "none"}; Score: {chunk.RerankScore:F4}; Source: {chunk.SourceType}]");
            if (string.Equals(chunk.DocumentType, "QA", StringComparison.OrdinalIgnoreCase))
            {
                AppendIfPresent(builder, "QA status", chunk.QAStatus);
                AppendIfPresent(builder, "Question", chunk.Title);
                AppendIfPresent(builder, "Verified answer", chunk.Solution);
            }
            AppendIfPresent(builder, "Документ", chunk.DocumentName ?? chunk.FileName);
            AppendIfPresent(builder, "Тип документа", chunk.DocumentType);
            AppendIfPresent(builder, "Категория", chunk.Category);
            AppendIfPresent(builder, "Модель", chunk.MachineModel);
            AppendIfPresent(builder, "Серийный номер", chunk.SerialNumber);
            AppendIfPresent(builder, "Страница", chunk.Page?.ToString());
            AppendIfPresent(builder, "Лист Excel", chunk.SheetName);
            AppendIfPresent(builder, "Строка", chunk.RowNumber?.ToString());
            AppendIfPresent(builder, "Раздел", chunk.SectionTitle);
            AppendIfPresent(builder, "Подраздел", chunk.SubsectionTitle);
            AppendIfPresent(builder, "Код ошибки", chunk.ErrorCode);
            AppendIfPresent(builder, "Ошибка", chunk.ErrorName);
            AppendIfPresent(builder, "Причина", chunk.Cause);
            AppendIfPresent(builder, "Решение", chunk.Solution);
            AppendIfPresent(builder, "Узел", chunk.NodeName);
            AppendIfPresent(builder, "Теги", chunk.Tags);
            builder.AppendLine(chunk.Text);
            builder.AppendLine("---");
        }

        return builder.ToString();
    }

    private async Task<IReadOnlyList<SearchHit>> KeywordSearchAsync(RagSearchRequest request, CancellationToken cancellationToken)
    {
        var isPostgres = IsPostgres();
        var query = isPostgres ? request.Question : BuildFtsQuery(request.Question);
        var fallbackQuery = isPostgres ? BuildPostgresOrQuery(request.Question) : null;
        if (string.IsNullOrWhiteSpace(query))
        {
            return Array.Empty<SearchHit>();
        }

        var connection = _db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken);
        }

        var result = new List<SearchHit>();
        await using var command = connection.CreateCommand();
        if (isPostgres)
        {
            command.CommandText = """
                SELECT f."ChunkId",
                       ts_rank_cd(to_tsvector('simple', coalesce(f."SearchText", '')), websearch_to_tsquery('simple', @query)) AS "RankScore"
                FROM "KnowledgeChunksFts" f
                LEFT JOIN "KnowledgeChunks" c ON c."Id" = f."ChunkId"
                LEFT JOIN "KnowledgeDocuments" d ON d."Id" = c."KnowledgeDocumentId"
                WHERE to_tsvector('simple', coalesce(f."SearchText", '')) @@ websearch_to_tsquery('simple', @query)
                  AND (
                        @machineId IS NULL
                        OR c."MachineId" = @machineId
                        OR d."AppliesToAllMachines" = TRUE
                        OR EXISTS (SELECT 1 FROM "KnowledgeDocumentTargets" target WHERE target."KnowledgeDocumentId" = d."Id"
                            AND (target."MachineId" = @machineId OR target."MachineModel" = @machineModel))
                        OR d."ComponentModelId" IS NOT NULL
                        OR (c."DocumentType" = 'QA' AND COALESCE(c."MachineModel", '') = '' AND COALESCE(c."SerialNumber", '') = '')
                        OR (@serialNumber IS NOT NULL AND COALESCE(c."SerialNumber", d."SerialNumber") <> '')
                        OR (
                            @machineModel IS NOT NULL
                            AND COALESCE(c."MachineModel", '') <> ''
                            AND (
                                @machineModel = c."MachineModel"
                                OR @machineModel LIKE c."MachineModel" || '-%'
                                OR @machineModel LIKE c."MachineModel" || ' %'
                                OR c."MachineModel" LIKE @machineModel || '-%'
                                OR c."MachineModel" LIKE @machineModel || ' %'
                            )
                        )
                        OR (@machineModel IS NOT NULL AND COALESCE(c."MachineModel", d."MachineModel") = @machineModel)
                      )
                ORDER BY "RankScore" DESC
                LIMIT @limit
                """;
            AddParameter(command, "@query", query);
            AddParameter(command, "@machineId", request.MachineId);
            AddParameter(command, "@machineModel", request.MachineModel);
            AddParameter(command, "@serialNumber", request.SerialNumber);
            AddParameter(command, "@limit", Math.Max(50, request.KeywordTopK));

            await ReadKeywordHitsAsync(command, result, isPostgres, cancellationToken);

            // websearch_to_tsquery требует совпадения всех значимых слов.
            // Для технических вопросов это слишком строго: "установить датчик S03"
            // должно находить "настроить датчик S03" по точным терминам датчик/S03.
            if (result.Count == 0 && !string.IsNullOrWhiteSpace(fallbackQuery))
            {
                await using var fallbackCommand = connection.CreateCommand();
                fallbackCommand.CommandText = """
                    SELECT f."ChunkId",
                           ts_rank_cd(to_tsvector('simple', coalesce(f."SearchText", '')), to_tsquery('simple', @query)) AS "RankScore"
                    FROM "KnowledgeChunksFts" f
                    LEFT JOIN "KnowledgeChunks" c ON c."Id" = f."ChunkId"
                    LEFT JOIN "KnowledgeDocuments" d ON d."Id" = c."KnowledgeDocumentId"
                    WHERE to_tsvector('simple', coalesce(f."SearchText", '')) @@ to_tsquery('simple', @query)
                      AND (
                            @machineId IS NULL
                            OR c."MachineId" = @machineId
                            OR d."AppliesToAllMachines" = TRUE
                            OR EXISTS (SELECT 1 FROM "KnowledgeDocumentTargets" target WHERE target."KnowledgeDocumentId" = d."Id"
                                AND (target."MachineId" = @machineId OR target."MachineModel" = @machineModel))
                            OR d."ComponentModelId" IS NOT NULL
                            OR (c."DocumentType" = 'QA' AND COALESCE(c."MachineModel", '') = '' AND COALESCE(c."SerialNumber", '') = '')
                            OR (@serialNumber IS NOT NULL AND COALESCE(c."SerialNumber", d."SerialNumber") <> '')
                            OR (
                                @machineModel IS NOT NULL
                                AND COALESCE(c."MachineModel", '') <> ''
                                AND (
                                    @machineModel = c."MachineModel"
                                    OR @machineModel LIKE c."MachineModel" || '-%'
                                    OR @machineModel LIKE c."MachineModel" || ' %'
                                    OR c."MachineModel" LIKE @machineModel || '-%'
                                    OR c."MachineModel" LIKE @machineModel || ' %'
                                )
                            )
                            OR (@machineModel IS NOT NULL AND COALESCE(c."MachineModel", d."MachineModel") = @machineModel)
                          )
                    ORDER BY "RankScore" DESC
                    LIMIT @limit
                    """;
                AddParameter(fallbackCommand, "@query", fallbackQuery);
                AddParameter(fallbackCommand, "@machineId", request.MachineId);
                AddParameter(fallbackCommand, "@machineModel", request.MachineModel);
                AddParameter(fallbackCommand, "@serialNumber", request.SerialNumber);
                AddParameter(fallbackCommand, "@limit", Math.Max(50, request.KeywordTopK));
                await ReadKeywordHitsAsync(fallbackCommand, result, isPostgres, cancellationToken);

                await _audit.WriteAsync("Rag.KeywordFallback.Used", new
                {
                    request.MachineId,
                    request.Question,
                    fallbackQuery,
                    hits = result.Select((hit, rank) => new { rank = rank + 1, hit.ChunkId, hit.KeywordScore })
                }, request.TraceId, cancellationToken);
            }
        }
        else
        {
            command.CommandText = """
                SELECT f.ChunkId, bm25(KnowledgeChunksFts) AS RankScore
                FROM KnowledgeChunksFts f
                LEFT JOIN KnowledgeChunks c ON c.Id = f.ChunkId
                LEFT JOIN KnowledgeDocuments d ON d.Id = c.KnowledgeDocumentId
                WHERE KnowledgeChunksFts MATCH $query
                  AND (
                        $machineId IS NULL
                        OR c.MachineId = $machineId
                        OR d.AppliesToAllMachines = 1
                        OR EXISTS (SELECT 1 FROM KnowledgeDocumentTargets target WHERE target.KnowledgeDocumentId = d.Id
                            AND (target.MachineId = $machineId OR target.MachineModel = $machineModel))
                        OR d.ComponentModelId IS NOT NULL
                        OR (c.DocumentType = 'QA' AND COALESCE(c.MachineModel, '') = '' AND COALESCE(c.SerialNumber, '') = '')
                        OR ($serialNumber IS NOT NULL AND COALESCE(c.SerialNumber, d.SerialNumber) <> '')
                        OR (
                            $machineModel IS NOT NULL
                            AND COALESCE(c.MachineModel, '') <> ''
                            AND (
                                $machineModel = c.MachineModel
                                OR $machineModel LIKE c.MachineModel || '-%'
                                OR $machineModel LIKE c.MachineModel || ' %'
                                OR c.MachineModel LIKE $machineModel || '-%'
                                OR c.MachineModel LIKE $machineModel || ' %'
                            )
                        )
                        OR ($machineModel IS NOT NULL AND COALESCE(c.MachineModel, d.MachineModel) = $machineModel)
                      )
                ORDER BY RankScore
                LIMIT $limit
                """;
            AddParameter(command, "$query", query);
            AddParameter(command, "$machineId", request.MachineId);
            AddParameter(command, "$machineModel", request.MachineModel);
            AddParameter(command, "$serialNumber", request.SerialNumber);
            AddParameter(command, "$limit", Math.Max(50, request.KeywordTopK));

            await ReadKeywordHitsAsync(command, result, isPostgres, cancellationToken);
        }

        return result;
    }

    private static async Task ReadKeywordHitsAsync(
        IDbCommand command,
        List<SearchHit> result,
        bool isPostgres,
        CancellationToken cancellationToken)
    {
        if (command is not DbCommand dbCommand)
        {
            return;
        }

        await using var reader = await dbCommand.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var rawScore = reader.GetDouble(1);
            var keywordScore = isPostgres ? Math.Max(0, rawScore) : Math.Max(0, -rawScore);
            result.Add(new SearchHit(reader.GetInt32(0), 0, keywordScore, 0, 0));
        }
    }

    private async Task<IReadOnlyList<ResolvedComponent>> ResolvePositionMatchesAsync(
        RagSearchRequest request, CancellationToken cancellationToken)
    {
        if (request.MachineId is not int machineId) return Array.Empty<ResolvedComponent>();
        var machine = await _db.Machines.AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == machineId, cancellationToken);
        if (machine == null) return Array.Empty<ResolvedComponent>();
        var installed = await _components.ResolveAsync(machine, cancellationToken);
        return PositionKeySearch.Match(request.Question, installed);
    }

    private async Task<IReadOnlyList<SearchHit>> PositionDocumentHitsAsync(
        IReadOnlyList<ResolvedComponent> matches, RagSearchRequest request, CancellationToken cancellationToken)
    {
        if (matches.Count == 0) return Array.Empty<SearchHit>();
        var componentIds = matches.Select(item => item.Component.Id).Distinct().ToList();
        var chunks = await _db.KnowledgeChunks.AsNoTracking()
            .Where(chunk => chunk.KnowledgeDocument != null
                && chunk.KnowledgeDocument.ComponentModelId.HasValue
                && componentIds.Contains(chunk.KnowledgeDocument.ComponentModelId.Value)
                && chunk.KnowledgeDocument.Status == "Published"
                && chunk.KnowledgeDocument.ClientDownloadAllowed
                && (chunk.KnowledgeDocument.SerialNumber == null
                    || chunk.KnowledgeDocument.SerialNumber == request.SerialNumber)
                && (chunk.KnowledgeDocument.Targets.Any(target => target.MachineId == request.MachineId
                    || target.MachineModel == request.MachineModel)
                    || !chunk.KnowledgeDocument.Targets.Any()
                        && (chunk.KnowledgeDocument.MachineId == null
                            || chunk.KnowledgeDocument.MachineId == request.MachineId)
                        && (chunk.KnowledgeDocument.MachineModel == null
                            || chunk.KnowledgeDocument.MachineModel == request.MachineModel)))
            .Select(chunk => new
            {
                chunk.Id, chunk.Text, chunk.Title, chunk.SectionTitle,
                ComponentModelId = chunk.KnowledgeDocument!.ComponentModelId!.Value
            })
            .Take(200)
            .ToListAsync(cancellationToken);
        var terms = ExtractTerms(request.Question).ToList();
        return chunks
            .Select(chunk => new
            {
                chunk.Id, chunk.ComponentModelId,
                Score = terms.Count(term => (chunk.Text + " " + chunk.Title + " " + chunk.SectionTitle)
                    .Contains(term, StringComparison.OrdinalIgnoreCase))
            })
            .GroupBy(chunk => chunk.ComponentModelId)
            .SelectMany(group => group.OrderByDescending(chunk => chunk.Score).Take(6))
            .OrderByDescending(chunk => chunk.Score)
            .Take(50)
            .Select((chunk, rank) => new SearchHit(chunk.Id, 0, 0, 0.5 - rank * 0.001, 0))
            .ToList();
    }

    private async Task CompleteMachineDataAsync(RagSearchRequest request, CancellationToken cancellationToken)
    {
        if (!request.MachineId.HasValue)
        {
            return;
        }

        var machine = await _db.Machines
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == request.MachineId.Value, cancellationToken);

        if (machine == null)
        {
            _logger.LogWarning("RAG machine was not found in SQLite. MachineId={MachineId}", request.MachineId);
            return;
        }

        request.MachineModel ??= machine.Model;
        request.SerialNumber ??= machine.SerialNumber;
    }

    private async Task<HashSet<int>> ResolveAllowedComponentsAsync(
        RagSearchRequest request, CancellationToken cancellationToken)
    {
        if (request.MachineId is not int machineId) return [];
        var machine = await _db.Machines.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == machineId, cancellationToken);
        if (machine == null) return [];
        return (await _components.ResolveAsync(machine, cancellationToken))
            .Select(x => x.Component.Id).ToHashSet();
    }

    private static string? DocumentExclusionReason(
        KnowledgeDocument? document, RagSearchRequest request, HashSet<int> allowedComponents)
    {
        if (document != null && document.DocumentKind != "Other"
            && (document.Status != "Published" || !document.ClientDownloadAllowed))
            return "Document is not published for clients";
        if (document?.Targets.Count > 0 && (request.MachineId.HasValue || !string.IsNullOrWhiteSpace(request.MachineModel))
            && !document.Targets.Any(target => target.MachineId == request.MachineId
                || target.MachineModel == request.MachineModel))
            return "Document target applicability";
        if (document?.ComponentModelId is int componentId
            && (!request.MachineId.HasValue || !allowedComponents.Contains(componentId)
                || document.Status != "Published" || !document.ClientDownloadAllowed
                || document.Targets.Count == 0 && document.MachineId != null && document.MachineId != request.MachineId
                || document.Targets.Count == 0 && !string.IsNullOrWhiteSpace(document.MachineModel)
                    && document.MachineModel != request.MachineModel
                || !string.IsNullOrWhiteSpace(document.SerialNumber)
                    && document.SerialNumber != request.SerialNumber))
            return "Component applicability";
        return null;
    }

    private static bool MatchesMachine(RagSearchRequest request, KnowledgeDocument? document,
        int? chunkMachineId, string? machineModel, string? serialNumber, string? documentType)
    {
        var machine = document?.Machine;
        var hasSerialRule = !string.IsNullOrWhiteSpace(serialNumber)
            && !string.Equals(serialNumber, machine?.SerialNumber, StringComparison.OrdinalIgnoreCase);
        var matchesSerialRule = !hasSerialRule
            || (!string.IsNullOrWhiteSpace(request.SerialNumber)
                && IsSerialNumberCompatible(serialNumber, request.SerialNumber));

        return !request.MachineId.HasValue
            || chunkMachineId == request.MachineId.Value
            || (matchesSerialRule && string.IsNullOrWhiteSpace(machineModel) && chunkMachineId == null)
            || (string.Equals(documentType, "QA", StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrWhiteSpace(machineModel)
                && string.IsNullOrWhiteSpace(serialNumber))
            || document?.AppliesToAllMachines == true
            || document?.Targets.Any(target => target.MachineId == request.MachineId
                || target.MachineModel == request.MachineModel) == true
            || (!string.IsNullOrWhiteSpace(request.MachineModel)
                && IsMachineModelCompatible(machineModel, request.MachineModel, documentType)
                && matchesSerialRule);
    }

    private async Task<List<RagChunkCandidate>> LoadCandidatesAsync(
        IReadOnlyList<SearchHit> hits,
        RagSearchRequest request,
        CancellationToken cancellationToken,
        HashSet<int>? allowedComponents = null)
    {
        var hitByChunkId = hits
            .GroupBy(x => x.ChunkId)
            .ToDictionary(x => x.Key, x => x.OrderByDescending(hit => hit.RrfScore).First());

        var chunkIds = hitByChunkId.Keys.ToList();
        var chunks = await _db.KnowledgeChunks
            .AsNoTracking()
            .Include(x => x.KnowledgeDocument)
            .ThenInclude(x => x!.Machine)
            .Include(x => x.KnowledgeDocument)
            .ThenInclude(x => x!.Targets)
            .Include(x => x.QAEntry)
            .Where(x => chunkIds.Contains(x.Id))
            .ToListAsync(cancellationToken);

        allowedComponents ??= await ResolveAllowedComponentsAsync(request, cancellationToken);

        var candidates = new List<RagChunkCandidate>();
        var filteredOut = new List<object>();
        foreach (var chunk in chunks)
        {
            if (chunk.QAEntryId.HasValue
                && !string.Equals(chunk.QAEntry?.Status, QAEntryStatuses.Verified, StringComparison.OrdinalIgnoreCase))
            {
                filteredOut.Add(new { chunk.Id, reason = "QA is not approved for client use" });
                continue;
            }
            if (chunk.QAEntry?.Scope == "Component"
                && (!request.MachineId.HasValue || chunk.QAEntry.ComponentModelId is not int qaComponentId
                    || !allowedComponents.Contains(qaComponentId)))
            {
                filteredOut.Add(new { chunk.Id, reason = "Component QA applicability" });
                continue;
            }

            var document = chunk.KnowledgeDocument;
            var documentExclusion = DocumentExclusionReason(document, request, allowedComponents);
            if (documentExclusion != null)
            {
                filteredOut.Add(new { chunk.Id, reason = documentExclusion });
                continue;
            }

            var machine = document?.Machine;
            var chunkMachineId = chunk.MachineId ?? document?.MachineId;
            var machineModel = chunk.MachineModel ?? document?.MachineModel ?? machine?.Model;
            var serialNumber = chunk.SerialNumber ?? document?.SerialNumber ?? machine?.SerialNumber;
            if (!MatchesMachine(request, document, chunkMachineId, machineModel, serialNumber, chunk.DocumentType))
            {
                filteredOut.Add(new
                {
                    chunk.Id,
                    chunkMachineId,
                    machineModel,
                    serialNumber,
                    documentName = document?.OriginalFileName,
                    reason = "Machine filter"
                });
                continue;
            }

            var hit = hitByChunkId[chunk.Id];
            candidates.Add(new RagChunkCandidate
            {
                ChunkId = chunk.Id,
                DocumentId = chunk.KnowledgeDocumentId,
                QAEntryId = chunk.QAEntryId,
                QAStatus = chunk.QAEntry?.Status,
                QASource = chunk.QAEntry?.Source,
                Text = chunk.Text,
                Category = string.IsNullOrWhiteSpace(chunk.Category) ? document?.Category : chunk.Category,
                MachineId = chunkMachineId,
                MachineModel = machineModel,
                SerialNumber = serialNumber,
                DocumentName = document?.OriginalFileName,
                Page = chunk.Page,
                FileName = chunk.FileName,
                DocumentType = chunk.DocumentType,
                Title = chunk.Title,
                NormalizedText = chunk.NormalizedText,
                SectionTitle = chunk.SectionTitle,
                SubsectionTitle = chunk.SubsectionTitle,
                ErrorName = chunk.ErrorName,
                ErrorCode = chunk.ErrorCode,
                Cause = chunk.Cause,
                Solution = chunk.Solution,
                NodeName = string.IsNullOrWhiteSpace(chunk.NodeName) ? chunk.QAEntry?.NodeName : chunk.NodeName,
                Tags = string.IsNullOrWhiteSpace(chunk.Tags) ? chunk.QAEntry?.Keywords : chunk.Tags,
                SearchQuestions = string.IsNullOrWhiteSpace(chunk.SearchQuestions)
                    ? chunk.QAEntry?.AlternativeQuestions : chunk.SearchQuestions,
                Operations = chunk.Operations,
                SheetName = chunk.SheetName,
                RowNumber = chunk.RowNumber,
                ColumnNames = chunk.ColumnNames,
                ChatDate = chunk.ChatDate,
                Participants = chunk.Participants,
                Topic = chunk.Topic,
                SourceChat = chunk.SourceChat,
                DenseScore = hit.DenseScore,
                KeywordScore = hit.KeywordScore,
                RrfScore = hit.RrfScore,
                RerankScore = hit.RrfScore,
                SourceType = chunk.Source
            });
        }

        await _audit.WriteAsync("Rag.Sqlite.CandidatesLoaded", new
        {
            request.MachineId,
            hitIds = chunkIds,
            loadedFromSqlite = chunks.Select(x => x.Id),
            candidates = candidates.Select(x => new
            {
                x.ChunkId,
                x.DocumentId,
                x.DocumentType,
                x.FileName,
                x.Page,
                x.SheetName,
                x.RowNumber,
                x.SectionTitle,
                x.ErrorName,
                x.NodeName,
                x.DenseScore,
                x.KeywordScore,
                x.RrfScore
            }),
            filteredOut
        }, request.TraceId, cancellationToken);

        return candidates;
    }

    private static List<RagChunkCandidate> Rerank(List<RagChunkCandidate> candidates, string question, QueryIntent queryIntent)
    {
        var terms = ExtractEntityTerms(question);
        foreach (var candidate in candidates)
        {
            var reasons = new List<string>
            {
                $"RRF {candidate.RrfScore:F4}"
            };

            var searchable = string.Join("\n",
                candidate.Text,
                candidate.Title,
                candidate.Category,
                candidate.MachineModel,
                candidate.ErrorName,
                candidate.ErrorCode,
                candidate.NodeName,
                candidate.Cause,
                candidate.Solution,
                candidate.SectionTitle,
                candidate.SubsectionTitle,
                candidate.SheetName,
                candidate.Tags,
                candidate.SearchQuestions,
                candidate.Operations);

            var exactMatches = terms.Count(term => searchable.Contains(term, StringComparison.OrdinalIgnoreCase));
            var titleAndAliases = string.Join(' ', candidate.Title, candidate.SearchQuestions,
                candidate.ErrorName, candidate.ErrorCode, candidate.NodeName, candidate.SectionTitle);
            var titleMatches = terms.Count(term => titleAndAliases.Contains(BotLexicalTerms.Stem(term),
                StringComparison.OrdinalIgnoreCase));
            var hasEntityMatch = titleMatches > 0;
            var isExactQaQuestion = false;
            var score = candidate.RrfScore + exactMatches * 0.08;
            if (exactMatches > 0)
            {
                reasons.Add($"exact terms +{exactMatches * 0.08:F2}");
            }
            if (titleMatches > 0)
            {
                score += titleMatches * 0.12;
                reasons.Add($"question/title terms +{titleMatches * 0.12:F2}");
            }

            if (string.Equals(candidate.DocumentType, "QA", StringComparison.OrdinalIgnoreCase))
            {
                var normalizedQuestion = NormalizeComparableText(question);
                var normalizedTitle = NormalizeComparableText(candidate.Title);
                if (!string.IsNullOrWhiteSpace(normalizedTitle)
                    && (normalizedQuestion == normalizedTitle
                        || normalizedQuestion.Contains(normalizedTitle, StringComparison.OrdinalIgnoreCase)
                        || normalizedTitle.Contains(normalizedQuestion, StringComparison.OrdinalIgnoreCase)))
                {
                    isExactQaQuestion = true;
                    score += 0.80;
                    reasons.Add("QA exact question match +0.80");
                }
            }

            if (string.Equals(candidate.SourceType, "ResolvedTicket", StringComparison.OrdinalIgnoreCase))
            {
                score += 0.25;
                reasons.Add("human-reviewed resolved chat +0.25");
            }

            if (!string.IsNullOrWhiteSpace(candidate.ErrorName) && exactMatches > 0)
            {
                score += 0.18;
                reasons.Add("error metadata +0.18");
            }

            if (queryIntent == QueryIntent.ErrorDiagnostic && !string.IsNullOrWhiteSpace(candidate.ErrorCode)
                && terms.Any(term => string.Equals(term, candidate.ErrorCode, StringComparison.OrdinalIgnoreCase)))
            {
                score += 0.80;
                reasons.Add("exact fault code +0.80");
            }

            if (!string.IsNullOrWhiteSpace(candidate.NodeName)
                && question.Contains(candidate.NodeName, StringComparison.OrdinalIgnoreCase))
            {
                score += 0.25;
                reasons.Add("node exact match +0.25");
            }

            var intentBoost = GetIntentDocumentTypeBoost(queryIntent, candidate.DocumentType);
            if (string.Equals(candidate.DocumentType, "QA", StringComparison.OrdinalIgnoreCase)
                && !hasEntityMatch
                && !isExactQaQuestion)
            {
                intentBoost = 0;
                score -= 0.15;
                reasons.Add("QA has no matching technical entity -0.15");
            }
            if (Math.Abs(intentBoost) > 0.0001)
            {
                score += intentBoost;
                reasons.Add($"intent {queryIntent}: {candidate.DocumentType ?? "Unknown"} {intentBoost:+0.00;-0.00}");
            }

            if (string.Equals(candidate.DocumentType, "QA", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(candidate.QAStatus, "Verified", StringComparison.OrdinalIgnoreCase))
                {
                    var verifiedBoost = hasEntityMatch || isExactQaQuestion ? 0.45 : 0.05;
                    score += verifiedBoost;
                    reasons.Add($"QA Verified +{verifiedBoost:F2}");
                }
                else if (string.Equals(candidate.QAStatus, "NeedsReview", StringComparison.OrdinalIgnoreCase))
                {
                    score += 0.05;
                    reasons.Add("QA NeedsReview +0.05");
                }
                else if (string.Equals(candidate.QAStatus, "Deprecated", StringComparison.OrdinalIgnoreCase))
                {
                    score -= 0.50;
                    reasons.Add("QA Deprecated -0.50");
                }
            }

            var specificityPenalty = BotQaTitleSpecificity.UnrequestedSensorPenalty(question, candidate);
            if (specificityPenalty < 0)
            {
                score += specificityPenalty;
                reasons.Add($"unrequested QA sensor identifiers {specificityPenalty:F2}");
            }

            candidate.RerankScore = score;
            candidate.RetrievalReason = string.Join("; ", reasons) + $"; final {score:F4}";
        }

        return candidates
            .OrderByDescending(x => x.RerankScore)
            .ThenByDescending(x => x.KeywordScore)
            .ThenByDescending(x => x.DenseScore)
            .ToList();
    }

    private static IReadOnlyList<string> ExtractEntityTerms(string question)
    {
        var ignored = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "как", "что", "где", "для", "или", "при", "надо", "нужно", "можно",
            "это", "этот", "эта", "есть", "нет", "меня", "теперь", "еще", "ещё",
            "станок", "станка", "станке", "машина", "машины", "пишет", "показывает",
            "ошибка", "ошибку", "ошибки", "авария", "проблема", "проблемы",
            "датчик", "датчика", "датчики", "датчиков", "sensor",
            "настроить", "настройка", "настройки", "установить", "регулировать", "регулировка",
            "проверить", "сделать", "работает", "работать", "setup", "adjust", "configure",
            "the", "and", "with", "this", "that", "machine", "shows", "error", "fault"
        };

        return Regex.Matches(question.ToLowerInvariant(), @"[\p{L}\p{N}][\p{L}\p{N}_-]{2,}|(?<!\d)\d{2}(?!\d)")
            .Select(x => x.Value)
            .Where(x => !ignored.Contains(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static ContextSelectionResult SelectContextChunks(
        IReadOnlyList<RagChunkCandidate> reranked,
        QueryIntent queryIntent,
        int finalTopK)
    {
        if (reranked.Count == 0)
        {
            return new ContextSelectionResult(
                new List<RagChunkCandidate>(),
                Array.Empty<object>(),
                Array.Empty<object>());
        }

        var preferredTypes = GetPreferredDocumentTypes(queryIntent);
        var lowPriorityTypes = GetLowPriorityDocumentTypes(queryIntent);
        var topScore = reranked.Max(x => x.RerankScore);
        var scoreWindow = topScore * 0.90;

        // Once a strong match exists, distant results are retrieval noise. Keep a
        // broad window for genuinely combined faults, whose two sources may score
        // differently, and retain the old behavior when no result is strong.
        var relevant = topScore >= 0.75
            ? reranked.Where(x => x.RerankScore >= Math.Max(0.25, topScore - 0.45)).ToList()
            : reranked.ToList();
        var groups = relevant
            .GroupBy(x => new ContextGroupKey(
                NormalizeKey(x.DocumentType),
                x.DocumentId,
                x.QAEntryId,
                NormalizeKey(x.SectionTitle)))
            .Select(group =>
            {
                var ordered = group.OrderByDescending(x => x.RerankScore).ToList();
                var best = ordered[0];
                var groupScore = ordered.Sum(x => Math.Max(0, x.RerankScore));
                var isPreferred = IsPreferredDocumentType(queryIntent, best.DocumentType);
                var isLowPriority = IsLowPriorityDocumentType(queryIntent, best.DocumentType);

                return new ContextGroup(
                    best.DocumentType ?? "Unknown",
                    best.DocumentId,
                    best.QAEntryId,
                    best.SectionTitle,
                    groupScore,
                    best.RerankScore,
                    isPreferred,
                    isLowPriority,
                    ordered);
            })
            // Проверенный QA должен выигрывать у большой группы документа.
            // Иначе одна таблица ошибок с множеством похожих строк может вытеснить точный вопрос-ответ.
            .OrderByDescending(x => x.Chunks.Any(IsVerifiedQa))
            .OrderByDescending(x => x.IsPreferred)
            .ThenBy(x => x.IsLowPriority)
            .ThenByDescending(x => x.BestScore)
            .ThenByDescending(x => x.GroupScore)
            .ToList();

        var contextCandidates = groups.Select((group, rank) => new
        {
            rank = rank + 1,
            group.DocumentType,
            group.DocumentId,
            group.QAEntryId,
            group.SectionTitle,
            group.GroupScore,
            group.BestScore,
            group.IsPreferred,
            group.IsLowPriority,
            chunksCount = group.Chunks.Count,
            preferredDocumentTypes = preferredTypes,
            lowPriorityDocumentTypes = lowPriorityTypes
        }).ToList();

        var selected = new List<RagChunkCandidate>();
        var rejected = new List<object>();

        var preferredGroups = groups.Where(x => x.IsPreferred).ToList();
        var selectedGroups = preferredGroups.Count > 0
            ? preferredGroups
            : groups.Where(x => !x.IsLowPriority).ToList();

        if (selectedGroups.Count == 0
            && queryIntent is not QueryIntent.Instruction
            && queryIntent is not QueryIntent.Setup)
        {
            selectedGroups = groups.Take(1).ToList();
        }

        foreach (var group in groups)
        {
            if (selectedGroups.Contains(group))
            {
                continue;
            }

            var reason = GetContextRejectionReason(group, queryIntent, preferredGroups.Count > 0, topScore, scoreWindow);
            reason ??= "Rejected: lower priority thematic group was not selected for the final LLM context.";
            rejected.AddRange(group.Chunks.Select(chunk => new
            {
                chunk.ChunkId,
                chunk.DocumentId,
                chunk.QAEntryId,
                chunk.QAStatus,
                chunk.DocumentType,
                chunk.DocumentName,
                chunk.FileName,
                chunk.SectionTitle,
                chunk.Title,
                chunk.RerankScore,
                reason
            }));
        }

        foreach (var group in selectedGroups)
        {
            foreach (var chunk in group.Chunks)
            {
                if (selected.Count >= finalTopK)
                {
                    break;
                }

                chunk.RetrievalReason = string.IsNullOrWhiteSpace(chunk.RetrievalReason)
                    ? $"context selected for {queryIntent}"
                    : $"{chunk.RetrievalReason}; context selected for {queryIntent}";
                selected.Add(chunk);
            }

            if (selected.Count >= finalTopK)
            {
                break;
            }
        }

        return new ContextSelectionResult(selected, contextCandidates, rejected);
    }

    private static string? GetContextRejectionReason(
        ContextGroup group,
        QueryIntent queryIntent,
        bool hasPreferredGroups,
        double topScore,
        double scoreWindow)
    {
        if (hasPreferredGroups && !group.IsPreferred)
        {
            return group.IsLowPriority
                ? $"Rejected: document type {group.DocumentType} has low priority for QueryIntent={queryIntent}."
                : $"Rejected: document type {group.DocumentType} does not match QueryIntent={queryIntent}.";
        }

        if (queryIntent is QueryIntent.Instruction or QueryIntent.Setup
            && string.Equals(group.DocumentType, "ErrorTable", StringComparison.OrdinalIgnoreCase))
        {
            return "Rejected: ErrorTable is excluded because the user did not ask about an error, alarm code, or diagnostics.";
        }

        if (group.BestScore >= scoreWindow && group.BestScore < topScore)
        {
            return "Rejected: score is within 10% of the best result, so the first result is not treated as automatically dominant.";
        }

        return null;
    }

    private static List<SearchHit> ReciprocalRankFusion(
        IReadOnlyList<QdrantDenseSearchHit> denseHits,
        IReadOnlyList<SearchHit> keywordHits)
    {
        var items = new Dictionary<int, SearchHit>();

        foreach (var hit in denseHits.Select((hit, index) => new { hit, rank = index + 1 }))
        {
            var existing = items.GetValueOrDefault(hit.hit.ChunkId);
            var rrf = (existing?.RrfScore ?? 0) + 1.0 / (RrfK + hit.rank);
            items[hit.hit.ChunkId] = new SearchHit(hit.hit.ChunkId, hit.hit.Score, existing?.KeywordScore ?? 0, rrf, 0);
        }

        foreach (var hit in keywordHits.Select((hit, index) => new { hit, rank = index + 1 }))
        {
            var existing = items.GetValueOrDefault(hit.hit.ChunkId);
            var rrf = (existing?.RrfScore ?? 0) + 1.0 / (RrfK + hit.rank);
            items[hit.hit.ChunkId] = new SearchHit(hit.hit.ChunkId, existing?.DenseScore ?? 0, hit.hit.KeywordScore, rrf, 0);
        }

        return items.Values
            .OrderByDescending(x => x.RrfScore)
            .ToList();
    }

    private static double CalculateConfidence(IReadOnlyList<RagChunkCandidate> chunks)
    {
        if (chunks.Count == 0)
        {
            return 0;
        }

        var best = chunks.Max(x => x.RerankScore);
        var support = Math.Min(0.06, chunks.Count * 0.01);
        return Math.Clamp(best + support, 0, 1);
    }

    private static RagSearchDebugInfo CreateDebugInfo(
        string query,
        string normalizedQuery,
        QueryIntent queryIntent,
        IReadOnlyList<QdrantDenseSearchHit>? vectorHits = null,
        IReadOnlyList<SearchHit>? keywordHits = null,
        IReadOnlyList<SearchHit>? mergedHits = null,
        IReadOnlyList<RagChunkCandidate>? rerankedHits = null)
    {
        return new RagSearchDebugInfo
        {
            Query = query,
            NormalizedQuery = normalizedQuery,
            QueryIntent = queryIntent.ToString(),
            VectorHits = vectorHits?.Select((hit, rank) => new RagSearchDebugHit
            {
                Rank = rank + 1,
                ChunkId = hit.ChunkId,
                DenseScore = hit.Score
            }).ToList() ?? (IReadOnlyList<RagSearchDebugHit>)Array.Empty<RagSearchDebugHit>(),
            KeywordHits = keywordHits?.Select((hit, rank) => ToDebugHit(hit, rank + 1)).ToList() ?? (IReadOnlyList<RagSearchDebugHit>)Array.Empty<RagSearchDebugHit>(),
            MergedHits = mergedHits?.Select((hit, rank) => ToDebugHit(hit, rank + 1)).ToList() ?? (IReadOnlyList<RagSearchDebugHit>)Array.Empty<RagSearchDebugHit>(),
            RerankedHits = rerankedHits?.Select((hit, rank) => new RagSearchDebugHit
            {
                Rank = rank + 1,
                ChunkId = hit.ChunkId,
                DenseScore = hit.DenseScore,
                KeywordScore = hit.KeywordScore,
                RrfScore = hit.RrfScore,
                RerankScore = hit.RerankScore,
                RetrievalReason = hit.RetrievalReason,
                QAEntryId = hit.QAEntryId,
                QAStatus = hit.QAStatus,
                DocumentType = hit.DocumentType
            }).ToList() ?? (IReadOnlyList<RagSearchDebugHit>)Array.Empty<RagSearchDebugHit>()
        };
    }

    private static RagSearchDebugHit ToDebugHit(SearchHit hit, int rank)
    {
        return new RagSearchDebugHit
        {
            Rank = rank,
            ChunkId = hit.ChunkId,
            DenseScore = hit.DenseScore,
            KeywordScore = hit.KeywordScore,
            RrfScore = hit.RrfScore,
            RerankScore = hit.RerankScore
        };
    }

    private static QueryIntent DetectQueryIntent(string question)
    {
        var text = question.ToLowerInvariant();

        // Жалобы на качество работы узла без явного кода ошибки чаще решаются настройкой по инструкции.
        if (ContainsAny(text, "плохо отрез", "не режет", "плохо реж", "рыхл", "заправк", "залом", "качество рез", "смят", "хвост", "knife", "cut quality"))
        {
            return QueryIntent.Instruction;
        }

        // Настройка и регулировка чаще всего находятся в инструкциях и QA, даже если в вопросе есть слово "датчик".
        if (ContainsAny(text, "настрой", "как настроить", "установ", "регулиров", "центрирован", "калибров", "setup", "setting", "adjust", "calibrat", "center"))
        {
            return QueryIntent.Setup;
        }

        if (ContainsAny(text, "инструкц", "как сделать", "порядок", "процедур", "manual", "instruction", "procedure", "how to"))
        {
            return QueryIntent.Instruction;
        }

        // Диагностика ошибок должна отдавать приоритет таблицам ошибок и сервисным отчетам.
        if (ContainsAny(text, "ошибка", "авария", "аварийн", "код ошибки", "сбой", "неисправн", "alarm", "error", "fault")
            || (ContainsAny(text, "датчик", "sensor") && ContainsAny(text, "проверь", "не срабаты", "не горит", "не видит", "диагност", "ошиб", "авар")))
        {
            return QueryIntent.ErrorDiagnostic;
        }

        if (ContainsAny(text, "обслужив", "смаз", "замен", "регламент", "профилактик", "maintenance", "service", "lubricat", "replace"))
        {
            return QueryIntent.Maintenance;
        }

        return QueryIntent.GeneralKnowledge;
    }

    private static double GetIntentDocumentTypeBoost(QueryIntent queryIntent, string? documentType)
    {
        if (string.IsNullOrWhiteSpace(documentType))
        {
            return 0;
        }

        return queryIntent switch
        {
            _ when string.Equals(documentType, "QA", StringComparison.OrdinalIgnoreCase) => 0.20,
            _ when string.Equals(documentType, "ChatLog", StringComparison.OrdinalIgnoreCase) => 0.20,
            QueryIntent.Instruction or QueryIntent.Setup => documentType switch
            {
                "Manual" => 0.30,
                "Instruction" => 0.30,
                "ErrorTable" => -0.30,
                _ => 0
            },
            QueryIntent.ErrorDiagnostic => documentType switch
            {
                "ErrorTable" => 0.30,
                "ServiceReport" => 0.30,
                "GeneralDocument" => -0.30,
                _ => 0
            },
            QueryIntent.Maintenance => documentType switch
            {
                "Manual" => 0.20,
                "Instruction" => 0.20,
                "ServiceReport" => 0.15,
                "ErrorTable" => -0.10,
                _ => 0
            },
            _ => 0
        };
    }

    private static string[] GetPreferredDocumentTypes(QueryIntent queryIntent)
    {
        return queryIntent switch
        {
            QueryIntent.Instruction or QueryIntent.Setup => new[] { "QA", "ChatLog", "Manual", "Instruction" },
            QueryIntent.ErrorDiagnostic => new[] { "QA", "ChatLog", "ErrorTable", "ServiceReport", "Manual" },
            QueryIntent.Maintenance => new[] { "QA", "ChatLog", "Manual", "Instruction", "ServiceReport" },
            _ => new[] { "QA", "ChatLog" }
        };
    }

    private static string[] GetLowPriorityDocumentTypes(QueryIntent queryIntent)
    {
        return queryIntent switch
        {
            QueryIntent.Instruction or QueryIntent.Setup => new[] { "ErrorTable" },
            QueryIntent.ErrorDiagnostic => new[] { "GeneralDocument" },
            QueryIntent.Maintenance => new[] { "ErrorTable" },
            QueryIntent.GeneralKnowledge => new[] { "ErrorTable" },
            _ => Array.Empty<string>()
        };
    }

    private static bool IsPreferredDocumentType(QueryIntent queryIntent, string? documentType)
    {
        return GetPreferredDocumentTypes(queryIntent)
            .Any(x => string.Equals(x, documentType, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsLowPriorityDocumentType(QueryIntent queryIntent, string? documentType)
    {
        return GetLowPriorityDocumentTypes(queryIntent)
            .Any(x => string.Equals(x, documentType, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsVerifiedQa(RagChunkCandidate chunk)
    {
        return string.Equals(chunk.DocumentType, "QA", StringComparison.OrdinalIgnoreCase)
            && string.Equals(chunk.QAStatus, "Verified", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsMachineModelCompatible(string? chunkModel, string? requestModel, string? documentType)
    {
        if (string.IsNullOrWhiteSpace(chunkModel) || string.IsNullOrWhiteSpace(requestModel))
        {
            return false;
        }

        var chunk = NormalizeModel(chunkModel);
        var request = NormalizeModel(requestModel);
        if (string.Equals(chunk, request, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IsModelSeriesPrefix(chunk, request) || IsModelSeriesPrefix(request, chunk);
    }

    private static bool IsModelSeriesPrefix(string series, string model)
    {
        return model.StartsWith(series + "-", StringComparison.OrdinalIgnoreCase)
            || model.StartsWith(series + " ", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeModel(string value)
    {
        return string.Join(' ', value.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    private static bool IsSerialNumberCompatible(string? rule, string? actual)
    {
        if (string.IsNullOrWhiteSpace(rule) || string.IsNullOrWhiteSpace(actual))
        {
            return false;
        }

        var normalizedActual = NormalizeSerial(actual);
        foreach (var part in rule.Split(',', ';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.Equals(NormalizeSerial(part), normalizedActual, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var range = Regex.Match(part, @"(?<!\d)(\d+)\s*[-–—]\s*(\d+)(?!\d)");
            if (!range.Success || !TryGetComparableSerialNumber(actual, out var actualNumber))
            {
                continue;
            }

            var from = int.Parse(range.Groups[1].Value);
            var to = int.Parse(range.Groups[2].Value);
            if (from > to)
            {
                (from, to) = (to, from);
            }

            if (actualNumber >= from && actualNumber <= to)
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryGetComparableSerialNumber(string serial, out int number)
    {
        var matches = Regex.Matches(serial, @"\d+");
        if (matches.Count == 0)
        {
            number = 0;
            return false;
        }

        var raw = matches[^1].Value.TrimStart('0');
        return int.TryParse(string.IsNullOrEmpty(raw) ? "0" : raw, out number);
    }

    private static string NormalizeSerial(string value)
    {
        return Regex.Replace(value.Trim(), @"\s+", "").ToUpperInvariant();
    }

    private static string NormalizeComparableText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        return Regex.Replace(value.ToLowerInvariant(), @"[^\p{L}\p{N}]+", " ").Trim();
    }

    private static string NormalizeKey(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? "Unknown" : value.Trim();
    }

    private static bool ContainsAny(string text, params string[] needles)
    {
        return needles.Any(needle => text.Contains(needle, StringComparison.OrdinalIgnoreCase));
    }

    private static string BuildFtsQuery(string question)
    {
        var terms = ExtractTerms(question)
            .Take(20)
            .Select(x => $"\"{x.Replace("\"", "\"\"")}\"");

        return string.Join(" OR ", terms);
    }

    private static string BuildPostgresOrQuery(string question)
    {
        var terms = ExtractTerms(question)
            .SelectMany(term => Regex.Split(term, @"[^\p{L}\p{N}]+"))
            .Select(term => term.Trim().ToLowerInvariant())
            .Where(term => term.Length >= 3 || term.Length == 2 && term.All(char.IsDigit))
            .Distinct()
            .Take(20)
            .ToList();

        if (terms.Count == 0)
        {
            return string.Empty;
        }

        // to_tsquery принимает операторы, поэтому оставляем только буквы/цифры.
        // Это сохраняет технические обозначения S03, SQ3, YV2, M12 и не ломает SQL.
        return string.Join(" | ", terms.Select(term => term.Replace("'", "''")));
    }

    private static IEnumerable<string> ExtractTerms(string text)
    {
        return TermRegex.Matches(text)
            .Select(x => x.Value.Trim().ToLowerInvariant())
            .Where(x => x.Length >= 3 || x.Length == 2 && x.All(char.IsDigit))
            .Distinct();
    }

    private static string NormalizeQuestion(string question)
    {
        return string.Join(' ', question.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    private static void AppendIfPresent(StringBuilder builder, string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            builder.AppendLine($"{label}: {value}");
        }
    }

    private static void AddParameter(IDbCommand command, string name, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }

    private bool IsPostgres()
    {
        return _db.Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) == true;
    }

    public sealed record SearchHit(int ChunkId, double DenseScore, double KeywordScore, double RrfScore, double RerankScore)
    {
        public double Score => Math.Max(DenseScore, KeywordScore);
    }

    private sealed record ContextGroupKey(string DocumentType, int? DocumentId, int? QAEntryId, string SectionTitle);

    private sealed record ContextGroup(
        string DocumentType,
        int? DocumentId,
        int? QAEntryId,
        string? SectionTitle,
        double GroupScore,
        double BestScore,
        bool IsPreferred,
        bool IsLowPriority,
        List<RagChunkCandidate> Chunks);

    private sealed record ContextSelectionResult(
        List<RagChunkCandidate> Selected,
        IReadOnlyList<object> ContextCandidates,
        IReadOnlyList<object> Rejected);
}

public enum QueryIntent
{
    ErrorDiagnostic,
    Instruction,
    Setup,
    Maintenance,
    GeneralKnowledge
}
