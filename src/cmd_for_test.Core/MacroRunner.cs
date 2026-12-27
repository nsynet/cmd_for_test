namespace CmdForTest.Core;

/// <summary>
/// 按执行计划顺序执行命令：每条命令开始前先在 [MinMs, MaxMs] 内随机生成本步等待毫秒数（随 Executing 进度发出），
/// 命令执行完成后按同一数值等待（随 Waiting 进度发出），最后一步同样等待后再返回。
/// 若计划含循环（某一步的后继指回已执行过的步骤），
/// 则沿每一步的 NextStepIndex 反复执行，直到取消令牌被触发（停止 / Esc）。
/// 传入 pause 时支持暂停：每步开始前以及等待前会等待继续；等待委托可使用
/// <see cref="MacroPauseController.DelayAsync"/> 让暂停冻结剩余等待时间。
/// </summary>
public static class MacroRunner
{
    public static async Task RunAsync(
        ExecutionPlan plan,
        Func<string, CancellationToken, Task> executeCommand,
        Func<int, CancellationToken, Task> delay,
        Action<MacroProgress>? onProgress = null,
        CancellationToken cancellationToken = default,
        Random? random = null,
        MacroPauseController? pause = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(executeCommand);
        ArgumentNullException.ThrowIfNull(delay);

        int total = plan.Steps.Count;
        if (total == 0)
        {
            return;
        }

        Random rng = random ?? Random.Shared;
        int index = 0;
        int executed = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (pause is not null)
            {
                await pause.WaitWhilePausedAsync(cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();

            MacroStep step = plan.Steps[index];
            executed++;

            // 在命令开始执行前就生成本步的随机延时，并同时随 Executing 进度发出，
            // 这样界面在命令执行期间即可显示当前步骤的“实际延时值”，不必等到命令结束。
            int waitMs = NextDelay(rng, step.MinMs, step.MaxMs);
            onProgress?.Invoke(new MacroProgress(executed, total, step, MacroPhase.Executing, waitMs));

            await executeCommand(step.Command, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();

            onProgress?.Invoke(new MacroProgress(executed, total, step, MacroPhase.Waiting, waitMs));

            if (pause is not null)
            {
                await pause.WaitWhilePausedAsync(cancellationToken);
            }

            await delay(waitMs, cancellationToken);

            if (step.IsLast)
            {
                break;
            }

            // 编号 0 可以有多个步骤（Id 均为 0），因此按计划中明确给出的后继步骤下标前进。
            int nextIndex = step.NextStepIndex;
            if (nextIndex < 0 || nextIndex >= total)
            {
                throw new InvalidOperationException(UiText.Pick(
                    $"执行计划无效：编号 {step.Id}（第 {step.RowNumber} 行）的后继步骤不在计划中",
                    $"Invalid execution plan: the successor of step {step.Id} (row {step.RowNumber}) is not in the plan"));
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
