namespace CmdForTest.Core;

/// <summary>
/// 按执行计划执行命令：每条命令开始前先在 [MinMs, MaxMs] 内随机生成本步等待毫秒数（随 Executing 进度发出），
/// 命令执行完成后按同一数值等待（随 Waiting 进度发出），最后一步同样等待后再返回。
/// 属于 RANDOM 随机组（RandomGroupId 相同且连续排列）的步骤：每次到达该组时先用随机数生成器打乱组内顺序，
/// 按本次随机顺序把组内每条命令各执行一次，然后按组内步骤的 NextStepIndex 继续（组后面一行；循环时跳回已走过的步骤）。
/// 若计划含循环（某一步的 NextStepIndex 指回已执行过的步骤），则沿每一步的 NextStepIndex 反复执行，
/// 直到取消令牌被触发（停止 / Esc）。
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
        int[] groupOrder = Array.Empty<int>();

        async Task ExecuteStepAsync(MacroStep step)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (pause is not null)
            {
                await pause.WaitWhilePausedAsync(cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();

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
        }

        while (true)
        {
            MacroStep entry = plan.Steps[index];
            int nextIndex;

            if (entry.RandomGroupId != 0)
            {
                // 收集与本步同组且连续排列的全部步骤下标（入口一定是组内表格顺序的第一条），生成并执行本次随机顺序。
                int groupId = entry.RandomGroupId;
                int start = index;
                while (start > 0 && plan.Steps[start - 1].RandomGroupId == groupId)
                {
                    start--;
                }

                int end = index;
                while (end + 1 < total && plan.Steps[end + 1].RandomGroupId == groupId)
                {
                    end++;
                }

                int count = end - start + 1;
                if (groupOrder.Length < count)
                {
                    groupOrder = new int[count];
                }

                for (int i = 0; i < count; i++)
                {
                    groupOrder[i] = start + i;
                }

                Shuffle(groupOrder, count, rng);
                nextIndex = plan.Steps[start].NextStepIndex;

                for (int i = 0; i < count; i++)
                {
                    await ExecuteStepAsync(plan.Steps[groupOrder[i]]);
                }
            }
            else
            {
                await ExecuteStepAsync(entry);
                nextIndex = entry.NextStepIndex;
            }

            if (nextIndex < 0)
            {
                break;
            }

            if (nextIndex >= total)
            {
                throw new InvalidOperationException(UiText.Pick(
                    $"执行计划无效：第 {entry.RowNumber} 行的后继步骤不在计划中",
                    $"Invalid execution plan: the successor of row {entry.RowNumber} is not in the plan"));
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

    /// <summary>Fisher–Yates 洗牌：就地打乱 items 的前 count 个元素。</summary>
    private static void Shuffle(int[] items, int count, Random rng)
    {
        for (int i = count - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (items[i], items[j]) = (items[j], items[i]);
        }
    }
}
