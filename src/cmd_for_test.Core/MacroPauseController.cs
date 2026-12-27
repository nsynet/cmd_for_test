using System.Diagnostics;

namespace CmdForTest.Core;

/// <summary>
/// 宏执行的协作式暂停控制器。
/// Pause 后执行器会在步骤开始前暂停；在等待期间调用 <see cref="DelayAsync"/> 时，
/// 计时会立即冻结并保留剩余毫秒数，Resume 后从剩余时间继续。
/// 取消（停止）与暂停相互独立：暂停期间取消会让等待立即抛出 OperationCanceledException。
/// 所有成员均可从不同线程安全调用。
/// </summary>
public sealed class MacroPauseController
{
    private readonly object _sync = new();
    private bool _paused;
    private TaskCompletionSource<bool> _resumed = CompletedSignal();
    private TaskCompletionSource<bool> _pauseRequested = NewSignal();

    /// <summary>当前是否处于暂停状态。</summary>
    public bool IsPaused
    {
        get
        {
            lock (_sync)
            {
                return _paused;
            }
        }
    }

    /// <summary>请求暂停；重复调用无效果。</summary>
    public void Pause()
    {
        TaskCompletionSource<bool>? signal = null;
        lock (_sync)
        {
            if (_paused)
            {
                return;
            }

            _paused = true;
            _resumed = NewSignal();
            signal = _pauseRequested;
        }

        signal.TrySetResult(true);
    }

    /// <summary>继续执行；重复调用无效果。</summary>
    public void Resume()
    {
        TaskCompletionSource<bool>? signal = null;
        lock (_sync)
        {
            if (!_paused)
            {
                return;
            }

            _paused = false;
            signal = _resumed;
            _pauseRequested = NewSignal();
        }

        signal.TrySetResult(true);
    }

    /// <summary>若当前处于暂停状态，则异步等待直到继续执行或被取消。</summary>
    public async Task WaitWhilePausedAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task waitTask;
            lock (_sync)
            {
                if (!_paused)
                {
                    return;
                }

                waitTask = _resumed.Task;
            }

            await waitTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 可暂停的等待：等待 <paramref name="milliseconds"/> 毫秒；
    /// 期间暂停会冻结剩余时间，继续后只补足剩余时长；取消立即结束。
    /// </summary>
    public async Task DelayAsync(int milliseconds, CancellationToken cancellationToken = default)
    {
        if (milliseconds < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(milliseconds));
        }

        long remainingTicks = TimeSpan.FromMilliseconds(milliseconds).Ticks;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            Task? resumeTask = null;
            Task? pauseSignal = null;
            lock (_sync)
            {
                if (_paused)
                {
                    resumeTask = _resumed.Task;
                }
                else
                {
                    pauseSignal = _pauseRequested.Task;
                }
            }

            if (resumeTask is not null)
            {
                await resumeTask.WaitAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (remainingTicks <= 0)
            {
                return;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var stopwatch = Stopwatch.StartNew();
            Task delayTask = Task.Delay(TimeSpan.FromTicks(remainingTicks), linked.Token);
            Task pauseTask = pauseSignal!.WaitAsync(linked.Token);
            Task completed = await Task.WhenAny(delayTask, pauseTask).ConfigureAwait(false);
            stopwatch.Stop();

            if (ReferenceEquals(completed, delayTask))
            {
                // 正常等到结束（若被取消，这里会抛出 OperationCanceledException）。
                await delayTask.ConfigureAwait(false);
                return;
            }

            // 等待期间被暂停（或被取消）：停掉未完成的计时任务，仅扣除暂停前实际流逝的时间。
            linked.Cancel();
            try
            {
                await delayTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 该取消来自上面的 linked.Cancel()，或来自外部取消令牌（下一次循环统一抛出）。
            }

            remainingTicks -= stopwatch.Elapsed.Ticks;
            if (remainingTicks < 0)
            {
                remainingTicks = 0;
            }

            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private static TaskCompletionSource<bool> NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource<bool> CompletedSignal()
    {
        TaskCompletionSource<bool> source = NewSignal();
        source.SetResult(true);
        return source;
    }
}
