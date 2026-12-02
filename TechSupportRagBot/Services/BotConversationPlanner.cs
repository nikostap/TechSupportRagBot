namespace TechSupportRagBot.Services;

/// <summary>Builds bounded retrieval queries from the current issue and its client-provided details.</summary>
public static class BotConversationPlanner
{
    private static readonly string[] References =
    [
        "это", "этот", "эта", "эти", "его", "ее", "её", "он", "она", "они", "тот", "там",
        "такой", "такая", "this", "that", "it", "same", "previous"
    ];

    public static bool RefersToCurrentIssue(string question, string? history)
    {
        if (string.IsNullOrWhiteSpace(history) || BotIssueBoundary.StartsDifferentFault(question, history))
            return false;
        var previous = BotConversationHistory.Parse(history)
            .Where(turn => turn.Role == "Клиент").Select(turn => turn.Text).TakeLast(3).ToArray();
        if (previous.Length == 0) return false;
        var normalized = question.ToLowerInvariant();
        if (References.Any(reference => ContainsWord(normalized, reference))) return true;

        static HashSet<string> TopicTerms(string text) =>
            System.Text.RegularExpressions.Regex.Matches(text.ToLowerInvariant(), @"[\p{L}]{5,}")
                .Select(match => match.Value[..5])
                .Where(term => term is not ("давле" or "настр" or "регул" or "прове" or "ошиб" or "работ"
                    or "стано" or "машин" or "пишет" or "какой" or "какая" or "какие" or "именно"))
                .ToHashSet();
        var currentTerms = TopicTerms(question);
        return currentTerms.Count > 0 && previous.Any(turn => TopicTerms(turn).Overlaps(currentTerms));
    }

    public static BotConversationPlan Create(string question, string? history, bool? forceFollowUp = null,
        BotTurnIntent interpretedIntent = BotTurnIntent.Unknown)
    {
        question = BotTurnClassifier.StripOpeningCourtesy(question.Trim());
        if (BotIssueBoundary.StartsDifferentFault(question, history))
            return new BotConversationPlan(question, question, false, string.Empty, false, false);
        var turns = BotConversationHistory.Parse(history);
        var clientTurns = turns.Where(x => x.Role == "Клиент").Select(x => x.Text).ToList();
        var previousClient = clientTurns.LastOrDefault();
        var previousBot = turns.LastOrDefault(x => x.Role == "Бот")?.Text;
        var hasExchange = !string.IsNullOrWhiteSpace(previousClient) && !string.IsNullOrWhiteSpace(previousBot);
        var asksForExplanation = hasExchange && BotExplanationRequest.IsPureRequest(question);
        var normalized = question.ToLowerInvariant();
        // A model may classify "part A, not part B" as negation. It still carries
        // a new technical detail and must go through retrieval, not the yes/no branch.
        var isConfirmation = BotTurnClassifier.ClassifyCommonReply(question) is not null
            || (question.Length <= 24 && interpretedIntent is BotTurnIntent.Affirmation or BotTurnIntent.Negation
                && !normalized.Contains(" а не ", StringComparison.Ordinal)
                && !normalized.Contains(" но не ", StringComparison.Ordinal));
        var isNegative = isConfirmation && (interpretedIntent == BotTurnIntent.Negation
            || normalized is "нет" or "no" or "не то" or "не это");
        var hasReference = References.Any(x => ContainsWord(normalized, x));
        var newQuestion = normalized.TrimStart('а', ' ', ',');
        var startsNewQuestion = new[] { "как ", "почему ", "можно ", "что делать", "где ", "какой ", "какое ", "какая ", "какие ", "какую ", "каких ", "каким ", "сколько ", "how ", "why ", "where ", "what ", "which " }
            .Any(x => newQuestion.StartsWith(x, StringComparison.Ordinal));
        var asksAboutPriorAnswer = asksForExplanation || (hasExchange && question.Length <= 120 && question.Contains('?')
            && SharesAnswerTopic(previousBot!, question));
        var answersBotQuestion = (previousBot?.Contains('?') == true
                || previousBot?.Contains("уточните", StringComparison.OrdinalIgnoreCase) == true
                || previousBot?.Contains("please specify", StringComparison.OrdinalIgnoreCase) == true)
            && question.Length <= 100 && !startsNewQuestion;
        var isShortDetail = question.Length <= 100 && !startsNewQuestion && !question.Contains('?');
        var isFollowUp = hasExchange && (asksForExplanation || (forceFollowUp ?? (isConfirmation || hasReference || answersBotQuestion || isShortDetail || asksAboutPriorAnswer
            || (startsNewQuestion && SharesTechnicalTerm(previousClient!, question)))));
        var lastBotQuestion = LastQuestion(previousBot);
        var needsChoice = isConfirmation && !isNegative
            && !BotTurnClassifier.AnswersLastQuestion(question, previousBot ?? string.Empty)
            && (lastBotQuestion.Contains(" или ", StringComparison.OrdinalIgnoreCase)
                || (lastBotQuestion.Contains('(') && lastBotQuestion.Contains(", ", StringComparison.OrdinalIgnoreCase)));
        var needsDetail = isConfirmation
            && !BotTurnClassifier.AnswersLastQuestion(question, previousBot ?? string.Empty)
            && (lastBotQuestion.Length == 0
                || lastBotQuestion.Contains("чем могу помочь", StringComparison.OrdinalIgnoreCase)
                || lastBotQuestion.Contains("ещё", StringComparison.OrdinalIgnoreCase)
                || lastBotQuestion.Contains("еще", StringComparison.OrdinalIgnoreCase)
                || lastBotQuestion.Contains("нужно уточнить", StringComparison.OrdinalIgnoreCase)
                || lastBotQuestion.Contains("признак", StringComparison.OrdinalIgnoreCase)
                || lastBotQuestion.Contains("симптом", StringComparison.OrdinalIgnoreCase)
                || lastBotQuestion.Contains("anything else", StringComparison.OrdinalIgnoreCase)
                || lastBotQuestion.Contains("additional", StringComparison.OrdinalIgnoreCase));

        if (!isFollowUp)
        {
            return new BotConversationPlan(question, question, false, string.Empty, false, false);
        }

        var positiveCorrection = PositiveCorrection(question);
        if (positiveCorrection is not null)
            return new BotConversationPlan(positiveCorrection, positiveCorrection, true,
                Truncate(previousBot ?? string.Empty, 4000), false, false, null,
                answersBotQuestion, positiveCorrection, asksAboutPriorAnswer, previousBot, true);
        if (previousClient is { Length: >= 12 } && !IsBareConfirmation(previousClient)
            && BotQuestionSpecificity.NeedsSymptom(previousClient)
            && !BotQuestionSpecificity.NeedsSymptom(question))
            return new BotConversationPlan(question, question, true,
                Truncate(previousBot ?? string.Empty, 4000), false, false, null,
                answersBotQuestion, question, asksAboutPriorAnswer, previousBot);

        // Keep every recent client clarification belonging to this issue. Bot answers can ask
        // for details, but must never become search facts. The prompt budget stays bounded.
        var issueStart = 0;
        for (var i = 1; i < clientTurns.Count; i++)
        {
            if (BotSimplePhrase.Match(clientTurns[i]) != null) continue;
            var earlier = string.Join("\n", clientTurns.Take(i).Select(x => $"Клиент: {x}"));
            if (PositiveCorrection(clientTurns[i]) is not null
                || (LooksLikeIndependentQuestion(clientTurns[i])
                    && !SharesTechnicalTerm(clientTurns[i - 1], clientTurns[i]))
                || (clientTurns[i - 1].Length >= 12 && !IsBareConfirmation(clientTurns[i - 1])
                    && BotQuestionSpecificity.NeedsSymptom(clientTurns[i - 1])
                    && !BotQuestionSpecificity.NeedsSymptom(clientTurns[i]))
                || BotIssueBoundary.StartsDifferentFault(clientTurns[i], earlier))
                issueStart = i;
        }
        var originalProblem = BotSimplePhrase.StripOpening(
            PositiveCorrection(clientTurns[issueStart]) ?? clientTurns[issueStart]);
        var resolvedReference = BotOrdinalReference.Resolve(question, previousBot);
        var details = clientTurns.Skip(issueStart + 1).Append(question)
            .Where(x => !IsBareConfirmation(x) && BotSimplePhrase.Match(x) == null
                && !BotExplanationRequest.IsPureRequest(x))
            .TakeLast(4)
            .Select(x => Truncate(BotSimplePhrase.StripOpening(x), 90))
            .ToArray();
        var detailText = Truncate(string.Join("; ", details), 190);
        if (resolvedReference is not null) detailText = $"{detailText}; {resolvedReference}";
        var searchQuestion = detailText.Length == 0 ? originalProblem
            : $"{Truncate(originalProblem, 190)}. Уточнения клиента: {detailText}";
        var focusedSearchQuestion = detailText.Length == 0 ? originalProblem
            : $"{detailText}. {Truncate(originalProblem, 160)}";
        return new BotConversationPlan(searchQuestion, focusedSearchQuestion, true, Truncate(previousBot ?? string.Empty, 4000), needsChoice, needsDetail, resolvedReference, answersBotQuestion, originalProblem, asksAboutPriorAnswer, previousBot);
    }

    private static bool LooksLikeIndependentQuestion(string value)
    {
        var text = value.Trim().ToLowerInvariant();
        return text.Length > 30 && !(References.Any(x => ContainsWord(text, x)) || text is "да" or "нет" or "yes" or "no");
    }

    private static bool IsBareConfirmation(string value)
    {
        var text = value.Trim().ToLowerInvariant();
        return text is "да" or "нет" or "ага" or "угу" or "верно" or "правильно"
            or "yes" or "no" or "yeah" or "yep" or "correct";
    }

    public static string LastQuestion(string? answer)
    {
        if (string.IsNullOrWhiteSpace(answer)) return string.Empty;
        var questionMark = answer.LastIndexOf('?');
        if (questionMark < 0) return string.Empty;
        var start = questionMark == 0 ? -1 : answer.LastIndexOfAny(['?', '!', '.', '\n'], questionMark - 1);
        return answer[(start + 1)..(questionMark + 1)].Trim();
    }

    private static string? PositiveCorrection(string question)
    {
        if (!question.TrimStart().StartsWith("нет", StringComparison.OrdinalIgnoreCase)
            && !question.Contains(" no,", StringComparison.OrdinalIgnoreCase)) return null;
        var match = System.Text.RegularExpressions.Regex.Match(question,
            @"\b(?:но|только|but|only)\b\s*[,—-]?\s*(.+)$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return match.Success && match.Groups[1].Value.Trim().Length >= 5
            ? match.Groups[1].Value.Trim() : null;
    }

    private static bool SharesTechnicalTerm(string previous, string current)
    {
        static HashSet<string> Terms(string value) => value.ToLowerInvariant()
            .Split(value.Where(x => !char.IsLetter(x)).Distinct().ToArray(), StringSplitOptions.RemoveEmptyEntries)
            .Where(x => x.Length >= 5 && x is not ("станка" or "станке" or "станок" or "machine"))
            .Select(x => x[..4]).ToHashSet();
        return Terms(previous).Overlaps(Terms(current));
    }

    private static bool SharesAnswerTopic(string answer, string question)
    {
        static HashSet<string> Terms(string value) => value.ToLowerInvariant()
            .Split(value.Where(x => !char.IsLetterOrDigit(x)).Distinct().ToArray(), StringSplitOptions.RemoveEmptyEntries)
            .Where(x => x.Length >= 6 && x is not ("какого" or "какими" or "каким" or "каких" or "который" or "которая" or "почему" or "можете" or "помочь" or "помогите"))
            .Select(x => x[..5]).ToHashSet();
        return Terms(answer).Overlaps(Terms(question));
    }

    private static string Truncate(string value, int length) => value.Length <= length ? value : value[..length];

    private static bool ContainsWord(string text, string word)
    {
        var index = text.IndexOf(word, StringComparison.OrdinalIgnoreCase);
        while (index >= 0)
        {
            var end = index + word.Length;
            if ((index == 0 || !char.IsLetterOrDigit(text[index - 1]))
                && (end == text.Length || !char.IsLetterOrDigit(text[end]))) return true;
            index = text.IndexOf(word, index + 1, StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }
}

public sealed record BotConversationPlan(string SearchQuestion, string FocusedSearchQuestion, bool IsFollowUp, string PreviousBotAnswer, bool NeedsChoiceClarification, bool NeedsDetailClarification, string? ResolvedReference = null, bool AnswersBotQuestion = false, string? OriginalProblem = null, bool AsksAboutPriorAnswer = false, string? LastBotAnswer = null, bool IsCorrection = false);
