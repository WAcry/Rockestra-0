using Rockestra.Core.Testing;

namespace Rockestra.Core.Tests;

public sealed class ManualTimeProviderWaitAsyncTests
{
    private static Task YieldToThreadPool()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ThreadPool.UnsafeQueueUserWorkItem(static t => t.TrySetResult(), tcs, preferLocal: false);
        return tcs.Task;
    }

    [Fact]
    public async Task WaitAsync_times_out_when_manual_time_is_advanced()
    {
        var timeProvider = new ManualTimeProvider(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));

        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitTask = never.Task.WaitAsync(TimeSpan.FromMilliseconds(10), timeProvider, CancellationToken.None);

        for (var i = 0; i < 200 && !waitTask.IsCompleted; i++)
        {
            timeProvider.Advance(TimeSpan.FromMilliseconds(1));
            await YieldToThreadPool();
        }

        await Assert.ThrowsAsync<TimeoutException>(async () => await waitTask);
    }
}

