namespace TechSupportRagBot.Services;

public static class BotDependencyRetry
{
    public const int MaxAttempts = 5;

    public static async Task<(T? Value, int FailedAttempts)> RunAsync<T>(
        Func<CancellationToken, Task<T?>> operation, TimeSpan attemptTimeout, CancellationToken cancellationToken)
        where T : class
    {
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var attemptCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attemptCancellation.CancelAfter(attemptTimeout);
            try
            {
                var value = await operation(attemptCancellation.Token);
                cancellationToken.ThrowIfCancellationRequested();
                if (value != null) return (value, attempt - 1);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (attempt < MaxAttempts)
                await Task.Delay(TimeSpan.FromMilliseconds(250 * (1 << (attempt - 1))), cancellationToken);
        }

        return (null, MaxAttempts);
    }
}
