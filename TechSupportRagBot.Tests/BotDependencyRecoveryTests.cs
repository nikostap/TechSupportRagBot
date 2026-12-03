using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Net;
using System.Net.Http.Json;
using TechSupportRagBot.Data;
using TechSupportRagBot.Models;
using TechSupportRagBot.Services;

namespace TechSupportRagBot.Tests;

public sealed class BotDependencyRecoveryTests
{
    [Theory]
    [InlineData("embedding", "Russian", "Бот временно недоступен.")]
    [InlineData("search", "English", "The bot is temporarily unavailable.")]
    [InlineData("answer", "Russian", "Бот временно недоступен.")]
    public async Task FiveDependencyFailuresResultInOperatorHandoff(string dependency, string language, string message)
    {
        using var provider = new TestProvider { FailedDependency = dependency };
        var result = await AnswerAsync(provider, language);

        Assert.Equal(5, provider.Calls[dependency]);
        Assert.True(result.ShouldEscalate);
        Assert.StartsWith(message, result.Text);
        Assert.Contains(result.DecisionSteps, step => step.Detail == "dependency_unavailable_operator_handoff");
        if (dependency != "answer")
        {
            Assert.False(provider.Calls.ContainsKey("answer"));
            Assert.True(result.SearchResult?.ShouldCallOperator);
        }
    }

    [Fact]
    public async Task BrokenEmbeddingCanRecoverAndDeliverAnAnswer()
    {
        using var provider = new TestProvider { FailedDependency = "embedding", FailuresBeforeSuccess = 2 };
        var result = await AnswerAsync(provider);

        Assert.Equal(3, provider.Calls["embedding"]);
        Assert.Equal(1, provider.Calls["search"]);
        Assert.Equal(1, provider.Calls["answer"]);
        Assert.False(result.ShouldEscalate);
        Assert.Contains("Проверьте показание в меню.", result.Text);
        Assert.Contains(result.DecisionSteps, step => step.Key == "BotTraceEmbeddingFailures" && step.Detail == "2");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EmptySearchOrValidNoAnswerDoesNotEscalateOrRetry(bool emptySearch)
    {
        using var provider = new TestProvider { EmptySearch = emptySearch, NoAnswerInContext = !emptySearch };
        var result = await AnswerAsync(provider);

        Assert.False(result.ShouldEscalate);
        Assert.Contains("По вашему вопросу нет информации", result.Text);
        Assert.Equal(1, provider.Calls["search"]);
        Assert.Equal(emptySearch ? 0 : 1, provider.Calls.GetValueOrDefault("answer"));
    }

    [Fact]
    public async Task CancelledRequestDoesNotStartAnotherAttempt()
    {
        using var cancellation = new CancellationTokenSource();
        var calls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => BotDependencyRetry.RunAsync<string>(token =>
        {
            calls++;
            cancellation.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult<string?>(null);
        }, TimeSpan.FromSeconds(1), cancellation.Token));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CustomerClosureCreatesDraftOnlyWhenOperatorReplied(bool operatorReplied)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var company = new Client { Name = "Test company" };
        var client = new ApplicationUser { Client = company };
        var colleague = new ApplicationUser { Client = company };
        var support = new ApplicationUser();
        var ticket = new Ticket
        {
            Title = "Test ticket", ClientUser = client, OperatorUser = support, Status = TicketStatuses.InProgress,
            Machine = new Machine { Name = "Test machine", Model = "L", SerialNumber = "800" },
            Messages = [new ChatMessage { AuthorUser = colleague, Text = "How do I check the reading?" }]
        };
        if (operatorReplied)
            ticket.Messages.Add(new ChatMessage { AuthorUser = support, Text = "Check the reading in the menu." });
        db.Tickets.Add(ticket);
        await db.SaveChangesAsync();

        using var provider = new TestProvider();
        using var http = new HttpClient(provider, disposeHandler: false);
        using var services = new ServiceCollection().BuildServiceProvider();
        var audit = new RagAuditLogger(WebApplication.CreateBuilder().Environment, NullLogger<RagAuditLogger>.Instance);
        var closing = new TicketClosingService(db,
            new ResolvedTicketKnowledgeService(CreateModel(db, http, services, Options.Create(new RagOptions())), audit));
        var confirmation = new ChatMessage { TicketId = ticket.Id, AuthorUserId = client.Id, IsBotMessage = true, Text = "Closed." };

        Assert.True(await closing.CloseAsync(ticket, null, confirmation, CancellationToken.None));
        await db.Entry(ticket).ReloadAsync();
        Assert.False(await closing.CloseAsync(ticket, null, null, CancellationToken.None));
        Assert.Equal(TicketStatuses.Closed, ticket.Status);
        Assert.NotNull(ticket.ClosedAt);
        Assert.Single(await db.ChatMessages.Where(x => x.TicketId == ticket.Id && x.IsBotMessage).ToListAsync());
        var drafts = await db.ResolvedAnswers.Where(x => x.TicketId == ticket.Id).ToListAsync();
        Assert.Equal(operatorReplied ? 1 : 0, provider.Calls.GetValueOrDefault("answer"));
        if (operatorReplied)
        {
            var draft = Assert.Single(drafts);
            Assert.Equal(ResolvedAnswerStatuses.Draft, draft.Status);
            Assert.Equal("Check the reading in the menu.", draft.Answer);
        }
        else
        {
            Assert.Empty(drafts);
        }
    }

    private static async Task<BotAnswerResult> AnswerAsync(TestProvider provider, string language = "Russian")
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        db.Machines.Add(new Machine { Id = 1, Name = "Test machine", Model = "L", SerialNumber = "800" });
        db.KnowledgeChunks.Add(new KnowledgeChunk
        {
            Id = 23, QAEntry = new QAEntry { Status = QAEntryStatuses.Verified },
            DocumentType = "QA", Source = "QA", Text = "Проверка показания в меню."
        });
        await db.SaveChangesAsync();

        using var http = new HttpClient(provider, disposeHandler: false);
        var environment = WebApplication.CreateBuilder().Environment;
        using var services = new ServiceCollection().BuildServiceProvider();
        var options = Options.Create(new RagOptions());
        var client = CreateModel(db, http, services, options);
        var audit = new RagAuditLogger(environment, NullLogger<RagAuditLogger>.Instance);
        var qdrant = new QdrantKnowledgeClient(http, options, NullLogger<QdrantKnowledgeClient>.Instance);
        var search = new RagSearchService(db, client, qdrant, NullLogger<RagSearchService>.Instance, audit,
            new ComponentCatalogService(db));
        var translation = new ChatTranslationService(http, Options.Create(new LibreTranslateOptions()),
            new LanguageDetectionService(environment, Options.Create(new FastTextLanguageOptions()), NullLogger<LanguageDetectionService>.Instance));
        return await new SupportBotService(client, search, NullLogger<SupportBotService>.Instance, audit, db, translation)
            .AnswerAsync("Как проверить показание?", 1, language);
    }

    private static OllamaClient CreateModel(ApplicationDbContext db, HttpClient http, ServiceProvider services,
        IOptions<RagOptions> options) => new(http, options, Options.Create(new OpenAiOptions()),
        Options.Create(new DeepSeekOptions()), Options.Create(new QwenOptions()), Options.Create(new AiTunnelOptions()),
        new SystemSettingsService(db, options, Options.Create(new StorageOptions())), NullLogger<OllamaClient>.Instance,
        new ApiUsageService(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<ApiUsageService>.Instance));

    private sealed class TestProvider : HttpMessageHandler
    {
        public string? FailedDependency { get; init; }
        public int FailuresBeforeSuccess { get; init; } = int.MaxValue;
        public bool EmptySearch { get; init; }
        public bool NoAnswerInContext { get; init; }
        public Dictionary<string, int> Calls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var dependency = request.RequestUri!.AbsolutePath switch
            {
                "/api/embed" => "embedding",
                "/api/generate" => "answer",
                var path when path.EndsWith("/points/search", StringComparison.Ordinal) => "search",
                _ => "translation"
            };
            Calls[dependency] = Calls.GetValueOrDefault(dependency) + 1;
            if (dependency == FailedDependency && Calls[dependency] <= FailuresBeforeSuccess)
                return Task.FromException<HttpResponseMessage>(new HttpRequestException("Simulated transport failure"));

            HttpContent content = dependency switch
            {
                "embedding" => JsonContent.Create(new { embeddings = new[] { new[] { 0.3f, 0.7f } } }),
                "search" when EmptySearch => JsonContent.Create(new { result = Array.Empty<object>() }),
                "search" => JsonContent.Create(new { result = new[] { new { score = 0.9, payload = new { chunkId = 23 } } } }),
                "answer" => JsonContent.Create(new { response = NoAnswerInContext
                    ? """{"status":"NO_ANSWER_IN_CONTEXT","clarification_options":[]}"""
                    : """{"status":"ANSWER","answer":"Проверьте показание в меню.","qa_ids":[]}""" }),
                _ => JsonContent.Create(new { translatedText = "Как проверить показание?" })
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }
}
