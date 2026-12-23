namespace CmdForTest.Core;

/// <summary>
/// 按执行计划顺序执行命令：每条命令执行完成后随机等待 [MinMs, MaxMs] 毫秒（闭区间），
/// 最后一步同样等待后再返回。若计划含循环（某一步的 ResolvedNextId 指回已执行过的步骤），
/// 则沿“下一个编号”反复执行，直到取消令牌被触发（停止 / Esc）。
/// </summary>
public static class MacroRunner
{
    public static async Task RunAsync(
        ExecutionPlan plan,
        Func<string, CancellationToken, Task> executeCommand,
        Func<int, CancellationToken, Task> delay,
        Action<MacroProgress>? onProgress = null,
        CancellationToken cancellationToken = default,
        Random? random = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(executeCommand);
        ArgumentNullException.ThrowIfNull(delay);

        int total = plan.Steps.Count;
        if (total == 0)
        {
            return;
        }

        var indexById = new Dictionary<int, int>(total);
        for (int i = 0; i < total; i++)
        {
            indexById[plan.Steps[i].Id] = i;
        }

        Random rng = random ?? Random.Shared;
        int index = 0;
        int executed = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            MacroStep step = plan.Steps[index];
            executed++;
            onProgress?.Invoke(new MacroProgress(executed, total, step, MacroPhase.Executing, 0));

            await executeCommand(step.Command, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();

            int waitMs = NextDelay(rng, step.MinMs, step.MaxMs);
            onProgress?.Invoke(new MacroProgress(executed, total, step, MacroPhase.Waiting, waitMs));

            await delay(waitMs, cancellationToken);

            if (step.IsLast)
            {
                break;
            }

            if (!indexById.TryGetValue(step.ResolvedNextId, out int nextIndex))
            {
                throw new InvalidOperationException(
                    $"执行计划无效：编号 {step.Id} 的下一个编号（解析结果 {step.ResolvedNextId}）不在计划中");
            }

            index = nextIndex;
        }
    }

    /// <summary>返回 [minMs, maxMs] 闭区间内的随机整数。</summary>
    public static int NextDelay(Random random, int minMs, int maxMs)
    {
        ArgumentNullException.ThrowIfNull(random);
        if (minMs < 0) throw new ArgumentOutOfRangeException(nameof(minMs));
        if (maxMs < minMs) throw new ArgumentOutOfRangeException(nameof(maxMs));

        long value = random.NextInt64(minMs, (long)maxMs + 1L);
        return (int)value;
    }
}
