using System.Text.RegularExpressions;

namespace TechSupportRagBot.Services;

public enum BotSimplePhraseKind { Thanks, Acknowledgement, Greeting, Farewell, WillCheck, Resolved }

/// <summary>Separates short social turns from diagnostic statements without discarding a following symptom.</summary>
public static class BotSimplePhrase
{
    private static readonly HashSet<string> Thanks = Set(
        "спасибо", "большое спасибо", "огромное спасибо", "спасибо большое", "спасибо вам",
        "спасибо за помощь", "выручили", "спасибо понятно", "спасибо все понятно",
        "спасибо все ясно", "спасибо разобрался", "спасибо разобралась", "спасибки", "спс",
        "благодарю", "благодарю вас", "очень благодарен", "очень благодарна",
        "ок спасибо", "окей спасибо", "понял спасибо", "поняла спасибо", "ясно спасибо",
        "thanks", "thank you", "many thanks", "thanks a lot", "thank you very much",
        "thanks for the help", "thank you for the help", "thanks that helps", "got it thanks",
        "okay thanks", "ok thanks");

    private static readonly HashSet<string> Acknowledgements = Set(
        "ок", "окей", "окей понял", "ок понял", "ок поняла", "хорошо", "ладно", "договорились",
        "понятно", "все понятно", "теперь понятно", "все ясно", "ясно", "понял", "поняла",
        "принято", "принял", "приняла", "услышал", "услышала", "разобрался", "разобралась",
        "отлично", "супер", "класс", "здорово",
        "ok", "okay", "alright", "all right", "got it", "understood", "i understand",
        "all clear", "makes sense", "great", "perfect", "roger");

    private static readonly HashSet<string> WillCheck = Set(
        "проверю", "попробую", "посмотрю", "сделаю", "отпишусь", "сообщу результат",
        "i will check", "i'll check", "i will try", "i'll try", "i'll take a look",
        "i'll do that", "i'll report back", "i'll let you know");

    private static readonly HashSet<string> Resolved = Set(
        "получилось", "помогло", "заработало", "все заработало", "теперь работает", "вопрос решен",
        "спасибо помогло", "спасибо получилось", "спасибо заработало",
        "it worked", "that worked", "that fixed it", "it works now", "issue resolved", "problem solved",
        "thanks it worked", "thanks that worked");

    private static readonly HashSet<string> Greetings = Set(
        "привет", "здравствуйте", "добрый день", "доброе утро", "добрый вечер", "здравствуй",
        "приветствую", "hello", "hi", "hey", "good morning", "good afternoon", "good evening");

    private static readonly HashSet<string> Farewells = Set(
        "пока", "до свидания", "до связи", "всего доброго", "всего хорошего", "бывай",
        "хорошего дня", "больше вопросов нет", "bye", "goodbye", "see you", "see you later", "take care",
        "have a nice day", "have a good day", "no more questions");

    private static readonly string[] OpeningPhrases = Thanks.Concat(Acknowledgements).Concat(Greetings)
        .Where(x => !x.Contains("работает", StringComparison.Ordinal) && !x.Contains("заработало", StringComparison.Ordinal))
        .OrderByDescending(x => x.Length).ToArray();

    private static readonly string[] AcknowledgementPrefixes =
        ["ок", "окей", "понял", "поняла", "ясно", "хорошо", "okay", "ok", "got it"];

    public static BotSimplePhraseKind? Match(string text)
    {
        var normalized = Normalize(text);
        var isQuestion = text.Contains('?') || text.Contains('？');
        if (Resolved.Contains(normalized)) return isQuestion ? null : BotSimplePhraseKind.Resolved;
        if (WillCheck.Contains(normalized)) return BotSimplePhraseKind.WillCheck;
        if (Thanks.Contains(normalized)) return BotSimplePhraseKind.Thanks;
        if (AcknowledgementPrefixes.Any(prefix => normalized.StartsWith(prefix + " ", StringComparison.Ordinal)
            && Thanks.Contains(normalized[(prefix.Length + 1)..]))) return BotSimplePhraseKind.Thanks;
        if (Acknowledgements.Contains(normalized)) return BotSimplePhraseKind.Acknowledgement;
        if (Greetings.Contains(normalized)) return BotSimplePhraseKind.Greeting;
        if (Farewells.Contains(normalized)) return isQuestion ? null : BotSimplePhraseKind.Farewell;
        return null;
    }

    public static bool ClosesTicket(BotSimplePhraseKind kind) =>
        kind is BotSimplePhraseKind.Farewell or BotSimplePhraseKind.Resolved;

    public static string BuildReply(BotSimplePhraseKind kind, string language)
    {
        var prefix = kind switch
        {
            BotSimplePhraseKind.Thanks => "BotShortThanks",
            BotSimplePhraseKind.Acknowledgement => "BotShortAcknowledgement",
            BotSimplePhraseKind.Greeting => "BotShortGreeting",
            BotSimplePhraseKind.WillCheck => "BotShortWillCheck",
            BotSimplePhraseKind.Resolved => "BotShortResolved",
            BotSimplePhraseKind.Farewell => "BotShortFarewell",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        return UiText.ForLanguage(language, prefix + Random.Shared.Next(1, 4));
    }

    public static string StripOpening(string text)
    {
        text = text.Trim();
        if (Match(text) != null) return text;
        for (var count = 0; count < 3; count++)
        {
            var comparable = text.ToLowerInvariant().Replace('ё', 'е');
            var prefix = OpeningPhrases.FirstOrDefault(phrase =>
                comparable.StartsWith(phrase, StringComparison.Ordinal)
                && text.Length > phrase.Length && !char.IsLetterOrDigit(text[phrase.Length]));
            if (prefix is null) break;
            var remainder = text[prefix.Length..].TrimStart(' ', '\t', ',', '.', '!', ':', ';', '—', '-');
            if (remainder.Length == 0) break;
            text = remainder;
        }
        return text;
    }

    private static HashSet<string> Set(params string[] phrases) =>
        phrases.Select(Normalize).ToHashSet(StringComparer.Ordinal);

    private static string Normalize(string text) =>
        Regex.Replace(text.Trim().ToLowerInvariant().Replace('ё', 'е'), @"[^\p{L}\p{N}]+", " ").Trim();
}
