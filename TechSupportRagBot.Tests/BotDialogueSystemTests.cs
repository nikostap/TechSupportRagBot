using TechSupportRagBot.Models;
using TechSupportRagBot.Services;

namespace TechSupportRagBot.Tests;

public sealed class BotDialogueSystemTests
{
    [Theory]
    [InlineData("ОК", BotSimplePhraseKind.Acknowledgement)]
    [InlineData("окей!", BotSimplePhraseKind.Acknowledgement)]
    [InlineData("Понятно", BotSimplePhraseKind.Acknowledgement)]
    [InlineData("Теперь понятно", BotSimplePhraseKind.Acknowledgement)]
    [InlineData("Ясно,", BotSimplePhraseKind.Acknowledgement)]
    [InlineData("Всё ясно", BotSimplePhraseKind.Acknowledgement)]
    [InlineData("Понял", BotSimplePhraseKind.Acknowledgement)]
    [InlineData("Принято", BotSimplePhraseKind.Acknowledgement)]
    [InlineData("Хорошо", BotSimplePhraseKind.Acknowledgement)]
    [InlineData("Ладно", BotSimplePhraseKind.Acknowledgement)]
    [InlineData("Договорились", BotSimplePhraseKind.Acknowledgement)]
    [InlineData("Отлично", BotSimplePhraseKind.Acknowledgement)]
    [InlineData("Супер", BotSimplePhraseKind.Acknowledgement)]
    [InlineData("Всё заработало", BotSimplePhraseKind.Resolved)]
    [InlineData("Вопрос решён", BotSimplePhraseKind.Resolved)]
    [InlineData("Теперь работает!", BotSimplePhraseKind.Resolved)]
    [InlineData("It works now", BotSimplePhraseKind.Resolved)]
    [InlineData("OK", BotSimplePhraseKind.Acknowledgement)]
    [InlineData("Got it", BotSimplePhraseKind.Acknowledgement)]
    [InlineData("Makes sense", BotSimplePhraseKind.Acknowledgement)]
    [InlineData("Спасибо", BotSimplePhraseKind.Thanks)]
    [InlineData("Спасибки", BotSimplePhraseKind.Thanks)]
    [InlineData("Спс", BotSimplePhraseKind.Thanks)]
    [InlineData("Огромное спасибо", BotSimplePhraseKind.Thanks)]
    [InlineData("Благодарю вас", BotSimplePhraseKind.Thanks)]
    [InlineData("Спасибо, всё понятно", BotSimplePhraseKind.Thanks)]
    [InlineData("Thanks, that helps", BotSimplePhraseKind.Thanks)]
    [InlineData("Привет", BotSimplePhraseKind.Greeting)]
    [InlineData("Здравствуйте", BotSimplePhraseKind.Greeting)]
    [InlineData("Добрый вечер", BotSimplePhraseKind.Greeting)]
    [InlineData("Hello", BotSimplePhraseKind.Greeting)]
    [InlineData("Пока", BotSimplePhraseKind.Farewell)]
    [InlineData("До связи", BotSimplePhraseKind.Farewell)]
    [InlineData("Хорошего дня", BotSimplePhraseKind.Farewell)]
    [InlineData("No more questions", BotSimplePhraseKind.Farewell)]
    [InlineData("Проверю", BotSimplePhraseKind.WillCheck)]
    [InlineData("Сообщу результат", BotSimplePhraseKind.WillCheck)]
    [InlineData("Goodbye", BotSimplePhraseKind.Farewell)]
    public async Task SimplePhrasesSkipTechnicalClassification(string reply, BotSimplePhraseKind kind)
    {
        Assert.Equal(kind, BotSimplePhrase.Match(reply));
        var result = await BotTurnClassifier.ClassifyAsync(reply, null, null!, CancellationToken.None);
        Assert.Equal(BotTurnIntent.Courtesy, result.Intent);
    }

    [Theory]
    [InlineData("Спасибо")]
    [InlineData("Большое спасибо!")]
    [InlineData("Ок, спасибо, всё понятно")]
    [InlineData("Благодарю вас")]
    [InlineData("Thanks, that helps")]
    [InlineData("До свидания")]
    public async Task CourtesyClosesTurnWithoutModelOrRetrieval(string reply)
    {
        const string history = "Клиент: Ошибка нет шпули\nБот: Проверьте индикатор 87.";
        var result = await BotTurnClassifier.ClassifyAsync(reply, history, null!, CancellationToken.None);
        Assert.Equal(BotTurnIntent.Courtesy, result.Intent);
        Assert.True(result.IsReliable);
        Assert.Null(BotTurnClassifier.ClassifyCommonReply(reply));
    }

    [Theory]
    [InlineData("Спасибо, но датчик не светится")]
    [InlineData("Спасибо, а теперь ошибка давления")]
    [InlineData("Пока датчик не горит")]
    [InlineData("Получилось?")]
    [InlineData("Заработало, но датчик не реагирует")]
    public void CourtesyWithNewTechnicalInformationStillNeedsRouting(string reply)
    {
        Assert.Null(BotTurnClassifier.ClassifyCourtesyReply(reply));
    }

    [Theory]
    [InlineData("ОК, а теперь ошибка низкое давление", "а теперь ошибка низкое давление")]
    [InlineData("Понял, датчик 87 не светится", "датчик 87 не светится")]
    [InlineData("Спасибки, теперь не крутится барабан", "теперь не крутится барабан")]
    [InlineData("Ок, спасибо, а теперь аварийный стоп", "а теперь аварийный стоп")]
    [InlineData("Hello, the machine shows low pressure", "the machine shows low pressure")]
    public void SimpleOpeningDoesNotBecomeSearchEvidence(string reply, string expected)
    {
        Assert.Null(BotSimplePhrase.Match(reply));
        Assert.Equal(expected, BotSimplePhrase.StripOpening(reply));
    }

    [Fact]
    public void PriorSimpleTurnsDoNotPolluteFollowUpSearch()
    {
        const string history = "Клиент: Ошибка нет шпули\nБот: Проверьте датчик 87.\n"
            + "Клиент: Спасибо\nБот: Пожалуйста.\n"
            + "Клиент: ОК\nБот: Хорошо.";
        var plan = BotConversationPlanner.Create("Датчик не светится", history, forceFollowUp: true);
        Assert.True(plan.IsFollowUp);
        Assert.Contains("Ошибка нет шпули", plan.SearchQuestion);
        Assert.Contains("Датчик не светится", plan.SearchQuestion);
        Assert.DoesNotContain("Спасибо", plan.SearchQuestion);
        Assert.DoesNotContain("ОК", plan.SearchQuestion);
    }

    [Theory]
    [InlineData("Спасибо, а теперь ошибка низкое давление")]
    [InlineData("Спасибо а теперь ошибка низкое давление")]
    [InlineData("Thanks, now low pressure error")]
    public async Task NewFaultAfterThanksStartsSeparateSearch(string reply)
    {
        const string history = "Клиент: Нет шпули\nБот: Проверьте датчик 87.\n"
            + "Клиент: Спасибо\nБот: Пожалуйста.";
        var technical = BotTurnClassifier.StripOpeningCourtesy(reply);
        Assert.DoesNotContain("Спасибо", technical, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("thanks", technical, StringComparison.OrdinalIgnoreCase);
        Assert.True(BotIssueBoundary.StartsDifferentFault(technical, history));
        var intent = await BotTurnClassifier.ClassifyAsync(reply, history, null!, CancellationToken.None);
        Assert.Equal(BotTurnIntent.NewQuestion, intent.Intent);
        var plan = BotConversationPlanner.Create(reply, history, interpretedIntent: intent.Intent);
        Assert.False(plan.IsFollowUp);
        Assert.Equal(technical, plan.SearchQuestion);
    }

    [Fact]
    public void TechnicalDetailAfterThanksIsRetainedWithoutCourtesyTerm()
    {
        const string history = "Клиент: Нет шпули\nБот: Проверьте индикатор 87.";
        var plan = BotConversationPlanner.Create("Спасибо, но датчик не светится", history,
            forceFollowUp: true);
        Assert.True(plan.IsFollowUp);
        Assert.Contains("датчик не светится", plan.SearchQuestion);
        Assert.DoesNotContain("Спасибо", plan.SearchQuestion);
    }

    [Theory]
    [InlineData("А еще пишет низкое давление")]
    [InlineData("А теперь аварийный стоп горит")]
    [InlineData("Теперь ошибка правого кожуха")]
    public async Task ExplicitAdditionalFaultStartsAFocusedSearch(string question)
    {
        const string history = "Клиент: Не видит шпулю\nБот: Проверьте датчик бункера.";

        Assert.True(BotIssueBoundary.StartsDifferentFault(question, history));
        Assert.Equal(BotTurnIntent.NewQuestion,
            (await BotTurnClassifier.ClassifyAsync(question, history, null!, CancellationToken.None)).Intent);
        var plan = BotConversationPlanner.Create(question, history);
        Assert.False(plan.IsFollowUp);
        Assert.Equal(question, plan.SearchQuestion);
    }

    [Theory]
    [InlineData("Серый")]
    [InlineData("Оранжевый")]
    public async Task SpokenChoiceAnswersLastBotQuestion(string answer)
    {
        const string history = "Клиент: Не видит шпулю\nБот: Индикатор серый или оранжевый?";

        var intent = await BotTurnClassifier.ClassifyAsync(answer, history, null!, CancellationToken.None);
        Assert.Equal(BotTurnIntent.Clarification, intent.Intent);
        var plan = BotConversationPlanner.Create(answer, history, interpretedIntent: intent.Intent);
        Assert.True(plan.IsFollowUp);
        Assert.False(plan.NeedsChoiceClarification);
        Assert.Contains(answer, plan.SearchQuestion);
    }

    [Fact]
    public void LastQuestionDoesNotBorrowEarlierAlternatives()
    {
        const string history = "Клиент: Не видит шпулю\n"
            + "Бот: Датчик смотрит на последнюю или предпоследнюю шпулю. Чем могу помочь ещё?";

        var plan = BotConversationPlanner.Create("Да", history);
        Assert.False(plan.NeedsChoiceClarification);
        Assert.True(plan.NeedsDetailClarification);
    }

    [Fact]
    public void DetailedObservationDoesNotBecomeBareAffirmation()
    {
        const string history = "Клиент: Горит аварийный стоп\n"
            + "Бот: Проверьте все кнопки и индикатор 73. Чем могу помочь ещё?";
        var plan = BotConversationPlanner.Create("Все кнопки отжаты, а сообщение осталось",
            history, interpretedIntent: BotTurnIntent.Affirmation);
        Assert.True(plan.IsFollowUp);
        Assert.False(plan.NeedsDetailClarification);
        Assert.Contains("сообщение осталось", plan.SearchQuestion);
    }

    [Fact]
    public void RejectedCauseDoesNotRemainInFocusedRetrievalQuestion()
    {
        const string history = "Клиент: Не видит шпулю и низкое давление\n"
            + "Бот: Проверьте оба узла.";

        var plan = BotConversationPlanner.Create("Нет, давление нормальное, только шпулю не видит",
            history, interpretedIntent: BotTurnIntent.Negation);
        Assert.True(plan.IsFollowUp);
        Assert.Equal("шпулю не видит", plan.SearchQuestion);
        Assert.True(plan.IsCorrection);
    }

    [Fact]
    public void DetailAfterRejectedCauseStaysOnTheRemainingIssue()
    {
        const string history = "Клиент: Не видит шпулю и низкое давление\n"
            + "Бот: Проверьте оба узла.\n"
            + "Клиент: Нет, давление нормальное, только шпулю не видит\n"
            + "Бот: Проверьте датчик шпули.";

        var plan = BotConversationPlanner.Create("Его индикатор не светится", history,
            interpretedIntent: BotTurnIntent.Clarification);
        Assert.True(plan.IsFollowUp);
        Assert.StartsWith("шпулю не видит", plan.SearchQuestion);
        Assert.DoesNotContain("давление", plan.SearchQuestion);
    }

    [Theory]
    [InlineData("Станок не работает", "Пишет нет шпули")]
    [InlineData("Машина сломалась", "Ролик не крутится")]
    public void SpecificDetailReplacesVagueOpening(string opening, string detail)
    {
        var history = $"Клиент: {opening}\nБот: Что именно происходит?";
        var plan = BotConversationPlanner.Create(detail, history, interpretedIntent: BotTurnIntent.Clarification);
        Assert.True(plan.IsFollowUp);
        Assert.Equal(detail, plan.OriginalProblem);
        Assert.DoesNotContain(opening, plan.SearchQuestion);
    }

    [Fact]
    public void SelectedMachineDesignationIsNotAFaultCode()
    {
        var machine = new Machine { Model = "L", Name = "L", SerialNumber = "800" };

        Assert.Null(BotTechnicalCode.Extract("Ошибка низкого давления на L-800", null, machine));
        Assert.Equal("E34", BotTechnicalCode.Extract("Ошибка E34 на L-800", null, machine));
        Assert.Equal("OC", BotTechnicalCode.Extract("Пишет OC, мотор не крутится", null, machine));
    }

    [Fact]
    public void SelectedMachineNumberDoesNotSuppressSensorImage()
    {
        var machine = new Machine { Model = "L", Name = "L", SerialNumber = "800" };
        var question = BotMachineMention.Remove("На L-800 ошибка низкое давление", machine);
        var qa = new RagChunkCandidate { QAEntryId = 91, QAStatus = "Verified", DocumentType = "QA",
            Title = "Ошибка низкое давление" };
        Assert.DoesNotContain("800", question);
        Assert.Equal(91, BotAnswerMediaSelector.SelectQaEntryId(question, [qa]));
    }

    [Fact]
    public void ExplicitPartNumberDoesNotUseAnotherDevicesQa()
    {
        var machine = new Machine { Model = "L", Name = "L", SerialNumber = "800" };
        var wrong = new RagChunkCandidate { DocumentType = "QA", Title = "Датчик E3RA-DP21" };
        var right = new RagChunkCandidate { DocumentType = "Manual", Title = "CSH-223", Text = "Геркон CSH-223" };
        Assert.Empty(BotIdentifierEvidenceGate.Select("Как подключить CSH-223?", machine, [wrong]));
        Assert.Equal([right], BotIdentifierEvidenceGate.Select("Как подключить CSH-223?", machine, [wrong, right]));
        Assert.Equal([wrong], BotIdentifierEvidenceGate.Select("На L-800 низкое давление", machine, [wrong]));
    }

    [Fact]
    public void VagueFirstReportAsksForAnObservableSymptom()
    {
        Assert.True(BotQuestionSpecificity.NeedsSymptom("Станок не работает"));
        Assert.True(BotQuestionSpecificity.NeedsSymptom("Эта штука перестала работать"));
        Assert.False(BotQuestionSpecificity.NeedsSymptom("Пишет нет шпули"));
        Assert.False(BotQuestionSpecificity.NeedsSymptom("Ошибка низкого давления"));
        Assert.False(BotQuestionSpecificity.NeedsSymptom("Датчик 87 не работает"));
    }

    [Theory]
    [InlineData("BotTraceNeedSymptom")]
    [InlineData("BotNeedSpecificSymptom")]
    [InlineData("BotTraceQueryRewritten")]
    [InlineData("BotTraceIssueMatchUncertain")]
    public void NewMessagesExistInBothLanguages(string key)
    {
        Assert.NotEqual(key, UiText.ForLanguage("ru", key));
        Assert.NotEqual(key, UiText.ForLanguage("en", key));
    }

    [Fact]
    public void DeduplicationKeepsAnInstructionWhenAllStepsWouldDisappear()
    {
        const string previous = "1. Проверьте разъём. 2. Проверьте питание.";
        const string answer = "Вот что нужно проверить:\n1. Проверьте разъём.\n2. Проверьте питание.\n"
            + "Если после этих действий ошибка остаётся, сообщите оператору.";

        Assert.Equal(answer, BotResponseDeduplicator.RemoveRepeatedSteps(answer, previous));
    }

    [Fact]
    public void TwoNamedFaultsCanEachSupplyTheirOwnImage()
    {
        RagChunkCandidate Qa(int id, string title, double score) => new()
        {
            QAEntryId = id, QAStatus = "Verified", DocumentType = "QA",
            Title = title, RerankScore = score
        };
        var chunks = new[]
        {
            Qa(1, "Ошибка нет шпули в бункере", 0.9),
            Qa(2, "Ошибка низкое давление", 1.0),
            Qa(3, "Ошибка при подаче шпули", 1.1)
        };

        Assert.Equal([1, 2], BotAnswerMediaSelector.SelectQaEntryIds(
            "Пишет нет шпули и низкое давление", chunks));
        Assert.Single(BotAnswerMediaSelector.SelectQaEntryIds("Пишет нет шпули", chunks));
        Assert.Single(BotAnswerMediaSelector.SelectQaEntryIds("Ошибка датчиков 85 и 81",
            [Qa(4, "Ошибка датчиков 85 и 81", 1.0), Qa(5, "Ошибка датчика 85", 0.8)]));
    }

    [Fact]
    public void SensorNumberCanMatchAnAliasWhenQaTitleUsesPlainLanguage()
    {
        var spool = new RagChunkCandidate
        {
            QAEntryId = 87, QAStatus = "Verified", DocumentType = "QA",
            Title = "Ошибка нет шпули в бункере?",
            SearchQuestions = "ошибка датчика 87; где находится датчик 87",
            RerankScore = 0.9
        };
        Assert.Equal(87, BotAnswerMediaSelector.SelectQaEntryId("Нет, 87 вообще не светится", [spool]));
    }

    [Fact]
    public void TwoFaultsKeepOnlyTheirMatchedQaInModelContext()
    {
        RagChunkCandidate Qa(int id, string title) => new()
        {
            QAEntryId = id, QAStatus = "Verified", DocumentType = "QA", Title = title
        };
        var pressure = Qa(1, "Ошибка низкое давление");
        var spool = Qa(2, "Ошибка нет шпули в бункере");
        var other = Qa(3, "Ошибки датчиков 85 и 81 при подаче шпули");
        var chunks = new[] { pressure, other, spool };
        Assert.Equal([pressure, spool], BotMultiIssueContextSelector.Select(
            "Пишет низкое давление и нет шпули", chunks));
        Assert.Equal(chunks, BotMultiIssueContextSelector.Select("Не видит шпулю", chunks));
    }

    [Fact]
    public void RussianWordComparisonAvoidsFalseFourLetterPrefix()
    {
        Assert.NotEqual(BotLexicalTerms.Stem("замечает"), BotLexicalTerms.Stem("замена"));
        Assert.Equal(BotLexicalTerms.Stem("шпулю"), BotLexicalTerms.Stem("шпули"));
        Assert.Equal(BotLexicalTerms.Stem("давление"), BotLexicalTerms.Stem("давления"));
    }

    [Fact]
    public void ExplicitSensorNumberRemovesUnrelatedQa()
    {
        var spool = new RagChunkCandidate { Title = "Ошибка нет шпули", SearchQuestions = "где датчик 87" };
        var pressure = new RagChunkCandidate { Title = "Низкое давление", SearchQuestions = "где датчик 91" };
        Assert.Equal([spool], BotNumericReferenceFilter.Select("Где находится датчик 87?", [spool, pressure]));
        Assert.Equal([spool, pressure], BotNumericReferenceFilter.Select("Ошибка на L-800", [spool, pressure]));
    }

    [Fact]
    public void ConversationalTwoFaultReportKeepsBothSources()
    {
        var spool = new RagChunkCandidate { QAEntryId = 1, DocumentType = "QA", QAStatus = "Verified",
            Title = "Ошибка нет шпули в бункере", RerankScore = 0.8 };
        var pressure = new RagChunkCandidate { QAEntryId = 2, DocumentType = "QA", QAStatus = "Verified",
            Title = "Низкое давление", RerankScore = 0.9 };
        var other = new RagChunkCandidate { QAEntryId = 3, DocumentType = "QA", QAStatus = "Verified",
            Title = "Неисправность датчиков подачи шпули", RerankScore = 0.7 };
        Assert.Equal([1, 2], BotAnswerMediaSelector.SelectQaEntryIds(
            "У меня одновременно пропала шпуля и пишет, что мало давления", [spool, pressure, other]));
        Assert.Equal([spool, pressure], BotMultiIssueContextSelector.Select(
            "У меня одновременно пропала шпуля и пишет, что мало давления", [spool, pressure, other]));
    }

    [Fact]
    public void SemanticIssueSelectionRequiresAStrongUnambiguousMatch()
    {
        Assert.Equal("Пропала шпуля", BotFollowUpQueryRewriter.Select(
            [("Пропала шпуля", 0.81), ("мало давления", 0.55)])?.Query);
        Assert.Equal("Нет шпули", BotFollowUpQueryRewriter.Select(
            [("Нет шпули", 0.46), ("низкое давление", 0.25)])?.Query);
        Assert.Null(BotFollowUpQueryRewriter.Select(
            [("Пропала шпуля", 0.67), ("мало давления", 0.64)]));
        Assert.Null(BotFollowUpQueryRewriter.Select(
            [("Пропала шпуля", 0.40), ("мало давления", 0.30)]));
        Assert.Null(BotFollowUpQueryRewriter.Select([("Пропала шпуля", 0.42)]));
        Assert.Equal(1, BotFollowUpQueryRewriter.Cosine([1, 0], [1, 0]), 5);
        Assert.Equal(0, BotFollowUpQueryRewriter.Cosine([1, 0], [0, 1]), 5);
    }
}
