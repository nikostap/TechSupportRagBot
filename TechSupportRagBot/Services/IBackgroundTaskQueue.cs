namespace TechSupportRagBot.Services;

public interface IBackgroundTaskQueue
{
    bool TryQueue(VideoProcessingTask task);

    ValueTask<VideoProcessingTask> DequeueAsync(CancellationToken cancellationToken);
}
