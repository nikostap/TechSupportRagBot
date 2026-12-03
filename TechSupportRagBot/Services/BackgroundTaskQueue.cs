using System.Threading.Channels;

namespace TechSupportRagBot.Services;

public class BackgroundTaskQueue : IBackgroundTaskQueue
{
    private readonly Channel<VideoProcessingTask> _queue = Channel.CreateBounded<VideoProcessingTask>(
        new BoundedChannelOptions(100)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait
        });

    public bool TryQueue(VideoProcessingTask task)
    {
        return _queue.Writer.TryWrite(task);
    }

    public ValueTask<VideoProcessingTask> DequeueAsync(CancellationToken cancellationToken)
    {
        return _queue.Reader.ReadAsync(cancellationToken);
    }
}
