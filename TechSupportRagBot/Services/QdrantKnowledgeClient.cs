using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using TechSupportRagBot.Models;

namespace TechSupportRagBot.Services;

public class QdrantKnowledgeClient
{
    private readonly HttpClient _httpClient;
    private readonly RagOptions _options;
    private readonly SystemSettingsService? _settings;
    private readonly ILogger<QdrantKnowledgeClient> _logger;

    public QdrantKnowledgeClient(
        HttpClient httpClient,
        Microsoft.Extensions.Options.IOptions<RagOptions> options,
        ILogger<QdrantKnowledgeClient> logger, SystemSettingsService? settings = null)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
        _settings = settings;
    }

    private async Task<string> CollectionAsync(CancellationToken token) =>
        _settings == null ? _options.CollectionName : (await _settings.GetEmbeddingIndexAsync(token)).Collection;

    public async Task<bool> UpsertAsync(KnowledgeChunk chunk, float[] vector, string source,
        CancellationToken cancellationToken = default, string? targetCollection = null)
    {
        try
        {
            var collection = targetCollection ?? await CollectionAsync(cancellationToken);
            if (targetCollection == null) await EnsureCollectionAsync(collection, vector.Length, cancellationToken);

            var pointId = string.IsNullOrWhiteSpace(chunk.QdrantPointId)
                ? new Guid(chunk.Id, 0, 0, new byte[8]).ToString()
                : chunk.QdrantPointId;

            var payload = new
            {
                points = new[]
                {
                    new
                    {
                        id = pointId,
                        vector,
                        payload = new
                        {
                            chunkId = chunk.Id,
                            documentId = chunk.KnowledgeDocumentId,
                            qaEntryId = chunk.QAEntryId,
                            machineId = chunk.MachineId,
                            machineModel = chunk.MachineModel,
                            serialNumber = chunk.SerialNumber,
                            category = chunk.Category,
                            documentType = chunk.DocumentType,
                            title = chunk.Title,
                            normalizedText = chunk.NormalizedText,
                            fileName = chunk.FileName,
                            page = chunk.Page,
                            sectionTitle = chunk.SectionTitle,
                            subsectionTitle = chunk.SubsectionTitle,
                            errorName = chunk.ErrorName,
                            errorCode = chunk.ErrorCode,
                            cause = chunk.Cause,
                            solution = chunk.Solution,
                            nodeName = chunk.NodeName,
                            sheetName = chunk.SheetName,
                            rowNumber = chunk.RowNumber,
                            columnNames = chunk.ColumnNames,
                            chatDate = chunk.ChatDate,
                            participants = chunk.Participants,
                            topic = chunk.Topic,
                            sourceChat = chunk.SourceChat,
                            text = chunk.Text,
                            source,
                            tags = chunk.Tags,
                            searchQuestions = chunk.SearchQuestions,
                            operations = chunk.Operations
                        }
                    }
                }
            };

            var response = await _httpClient.PutAsJsonAsync(
                $"{_options.QdrantBaseUrl.TrimEnd('/')}/collections/{collection}/points?wait=true",
                payload,
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            chunk.QdrantPointId = pointId;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<IReadOnlyList<string>> SearchAsync(float[] vector, int machineId, int limit = 5, CancellationToken cancellationToken = default)
    {
        try
        {
            var request = new
            {
                vector,
                limit,
                with_payload = true,
                filter = new
                {
                    should = new object[]
                    {
                        new { key = "machineId", match = new { value = machineId } },
                        new { is_empty = new { key = "machineId" } }
                    }
                }
            };

            var response = await _httpClient.PostAsJsonAsync(
                $"{_options.QdrantBaseUrl.TrimEnd('/')}/collections/{await CollectionAsync(cancellationToken)}/points/search",
                request,
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                return Array.Empty<string>();
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(json);

            if (!document.RootElement.TryGetProperty("result", out var result))
            {
                return Array.Empty<string>();
            }

            return result.EnumerateArray()
                .Select(x => x.GetProperty("payload"))
                .Where(x => x.TryGetProperty("text", out _))
                .Select(x => x.GetProperty("text").GetString())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Cast<string>()
                .ToList();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    public async Task<IReadOnlyList<QdrantDenseSearchHit>> DenseSearchAsync(
        float[] vector, RagSearchRequest request, CancellationToken cancellationToken = default) =>
        await TryDenseSearchAsync(vector, request, cancellationToken) ?? Array.Empty<QdrantDenseSearchHit>();

    public async Task<IReadOnlyList<QdrantDenseSearchHit>?> TryDenseSearchAsync(
        float[] vector,
        RagSearchRequest request,
        CancellationToken cancellationToken = default,
        IReadOnlyList<int>? applicableDocumentIds = null)
    {
        try
        {
            var filterItems = new List<object>();
            if (request.MachineId.HasValue)
            {
                filterItems.Add(new { key = "machineId", match = new { value = request.MachineId.Value } });
                filterItems.Add(new { is_empty = new { key = "machineId" } });
            }

            // Совместимость модели (включая серии) и правила серийных номеров
            // проверяются после dense-поиска. Точный фильтр здесь исключал QA,
            // заданные только для модели, а также глобальные QA без модели.

            object? filter = filterItems.Count == 0 ? null : new { should = filterItems };
            if (applicableDocumentIds != null)
            {
                var qaFilter = new
                {
                    must = new[] { new { key = "source", match = new { value = "QA" } } },
                    should = filterItems.Count == 0 ? null : filterItems
                };
                filter = applicableDocumentIds.Count == 0 ? qaFilter : new
                {
                    should = new object[]
                    {
                        qaFilter,
                        new { key = "documentId", match = new { any = applicableDocumentIds } }
                    }
                };
            }

            var payload = new
            {
                vector,
                limit = request.DenseTopK,
                with_payload = true,
                filter
            };

            using var response = await _httpClient.PostAsJsonAsync(
                $"{_options.QdrantBaseUrl.TrimEnd('/')}/collections/{await CollectionAsync(cancellationToken)}/points/search",
                payload,
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogWarning(
                    "Qdrant dense search failed. Status={StatusCode}, Body={Body}",
                    (int)response.StatusCode,
                    error);
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var hits = new List<QdrantDenseSearchHit>();
            foreach (var item in result.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("payload", out var hitPayload) || hitPayload.ValueKind != JsonValueKind.Object
                    || !hitPayload.TryGetProperty("chunkId", out var chunkIdElement)
                    || chunkIdElement.ValueKind != JsonValueKind.Number || !chunkIdElement.TryGetInt32(out var chunkId))
                {
                    continue;
                }

                var score = item.TryGetProperty("score", out var scoreElement) && scoreElement.ValueKind == JsonValueKind.Number
                    && scoreElement.TryGetDouble(out var parsedScore) ? parsedScore : 0;

                hits.Add(new QdrantDenseSearchHit(chunkId, score));
            }

            return hits.Count == 0 && result.GetArrayLength() > 0 ? null : hits;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or JsonException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _logger.LogWarning(ex, "Qdrant dense search request failed.");
            return null;
        }
    }

    public async Task DeletePointsAsync(IEnumerable<string?> pointIds, CancellationToken cancellationToken = default)
    {
        var ids = pointIds
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x!)
            .Distinct()
            .ToArray();

        if (ids.Length == 0)
        {
            return;
        }

        try
        {
            await _httpClient.PostAsJsonAsync(
                $"{_options.QdrantBaseUrl.TrimEnd('/')}/collections/{await CollectionAsync(cancellationToken)}/points/delete?wait=true",
                new { points = ids },
                cancellationToken);
        }
        catch
        {
            // SQLite remains the source of truth; Qdrant may be offline locally.
        }
    }

    public async Task<int> GetCollectionVectorSizeAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await _httpClient.GetAsync(
                $"{_options.QdrantBaseUrl.TrimEnd('/')}/collections/{await CollectionAsync(cancellationToken)}",
                cancellationToken);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return 0;
            }
            if (!response.IsSuccessStatusCode)
            {
                return -1;
            }

            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            return json.RootElement
                .GetProperty("result")
                .GetProperty("config")
                .GetProperty("params")
                .GetProperty("vectors")
                .GetProperty("size")
                .GetInt32();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read Qdrant collection vector size.");
            return -1;
        }
    }

    public async Task<bool> CreateCollectionAsync(string collection, int vectorSize, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.PutAsJsonAsync(
            $"{_options.QdrantBaseUrl.TrimEnd('/')}/collections/{collection}",
            new { vectors = new { size = vectorSize, distance = "Cosine" } }, cancellationToken);
        return response.IsSuccessStatusCode;
    }

    public async Task DeleteCollectionAsync(string collection, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.DeleteAsync(
            $"{_options.QdrantBaseUrl.TrimEnd('/')}/collections/{collection}", cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    private async Task EnsureCollectionAsync(string collection, int vectorSize, CancellationToken cancellationToken)
    {
        var response = await _httpClient.GetAsync(
            $"{_options.QdrantBaseUrl.TrimEnd('/')}/collections/{collection}",
            cancellationToken);

        if (response.IsSuccessStatusCode)
        {
            return;
        }

        await _httpClient.PutAsJsonAsync(
            $"{_options.QdrantBaseUrl.TrimEnd('/')}/collections/{collection}",
            new
            {
                vectors = new
                {
                    size = vectorSize,
                    distance = "Cosine"
                }
            },
            cancellationToken);
    }
}

public sealed record QdrantDenseSearchHit(int ChunkId, double Score);
