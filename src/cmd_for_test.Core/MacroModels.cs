namespace CmdForTest.Core;

/// <summary>右侧表格中的一行原始输入（全部保留为字符串，便于精确定位空白/格式错误）。</summary>
public sealed record MacroRowData
{
    /// <summary>界面上的行号，从 1 开始，用于错误提示。</summary>
    public int RowNumber { get; init; }
    public string Command { get; init; } = string.Empty;
    public string Min { get; init; } = string.Empty;
    public string Max { get; init; } = string.Empty;
    /// <summary>跳转关键字：空白=普通行；只允许 RANDOM（随机组）、_LOOP（循环起始行）、GOTO_LOOP（循环回跳行）。</summary>
    public string Keyword { get; init; } = string.Empty;
}

/// <summary>与界面列对应的字段名，用于拼接可读的错误信息（随当前语言切换）。</summary>
public static class MacroField
{
    public static string MacroSteps => UiText.Pick("宏步骤", "Macro Steps");
    public static string Command => UiText.Pick("命令字符串", "Command String");
    public static string Min => UiText.Pick("最小等待", "Min Wait");
    public static string Max => UiText.Pick("最大等待", "Max Wait");
    public static string Keyword => UiText.Pick("跳转关键字", "Jump Keyword");
    public static string SerialPort => UiText.Pick("串口号", "Serial Port");
}

/// <summary>一条校验问题。RowNumber 为 null 表示不属于某一行的全局问题（如没有可执行步骤）。</summary>
public sealed record ValidationIssue(int? RowNumber, string Field, string Message)
{
    public string Display =>
        RowNumber is int row
            ? UiText.Pick($"第 {row} 行 · {Field}：{Message}", $"Row {row} · {Field}: {Message}")
            : UiText.Pick($"{Field}：{Message}", $"{Field}: {Message}");
}

/// <summary>
/// 通过校验后的一个可执行步骤（对应一条非空命令）。
/// MinMs/MaxMs 为应用空白默认值（1000 ms）后的实际等待范围。
/// RandomGroupId 为 0 表示普通步骤；大于 0 表示属于同一个 RANDOM 随机组：
/// 同一组的步骤在 Steps 中连续排列，运行时每次到达该组，组内步骤按随机顺序各执行一次后再离开本组。
/// NextStepIndex 为执行完本步所在块（普通步骤本身，或整个 RANDOM 随机组）之后要进入的步骤在 Steps 中的 0 起始下标；
/// -1 表示执行完后计划结束（IsLast 为 true）。存在 _LOOP / GOTO_LOOP 循环时，循环内最后一步的 NextStepIndex
/// 指回循环起始步骤（GOTO_LOOP 行的命令执行并等待后才回跳）。
/// </summary>
public sealed record MacroStep(
    int RowNumber,
    string Command,
    int MinMs,
    int MaxMs,
    bool IsLast,
    int NextStepIndex,
    int RandomGroupId);

/// <summary>
/// 完整的执行计划。
/// Steps 为从表格第 1 行起按顺序（含 _LOOP / GOTO_LOOP 循环与 RANDOM 随机组）可达的全部可执行步骤：
/// 普通行每行一个步骤；一个 RANDOM 随机组的成员按表格顺序连续排列在 Steps 中，并共享同一个 RandomGroupId（从 1 开始编号）。
/// 存在 _LOOP / GOTO_LOOP 循环时，第 1 行到 _LOOP 之前的步骤只执行一次，_LOOP 到 GOTO_LOOP 之间的步骤反复执行。
/// UnexecutedRowNumbers 为没有作为可执行步骤执行的行号（升序）：空白占位行、命令留空的 _LOOP / GOTO_LOOP 纯标记行，
/// 以及位于 GOTO_LOOP 之后不可达的行。
/// IsLooping 为 true 表示存在 _LOOP / GOTO_LOOP 循环，运行时将反复执行直到用户停止（停止 / Esc）；
/// 否则从第一步执行到 IsLast 的步骤后正常结束。
/// </summary>
public sealed record ExecutionPlan(
    IReadOnlyList<MacroStep> Steps,
    IReadOnlyList<int> UnexecutedRowNumbers,
    bool IsLooping = false)
{
    /// <summary>计划中是否包含 RANDOM 随机组。</summary>
    public bool HasRandomGroups => Steps.Any(s => s.RandomGroupId != 0);
}

public sealed record PlanResult(
    bool IsValid,
    ExecutionPlan? Plan,
    IReadOnlyList<ValidationIssue> Errors)
{
    public static PlanResult Ok(ExecutionPlan plan) => new(true, plan, Array.Empty<ValidationIssue>());

    public static PlanResult Fail(IReadOnlyList<ValidationIssue> errors) => new(false, null, errors);
}

public enum MacroPhase
{
    Executing,
    Waiting,
}

/// <summary>
/// 执行进度：先进入 Executing（DelayMs 已是本步本次实际随机等待毫秒数），
/// 命令结束后进入 Waiting（DelayMs 与 Executing 相同；等待前若暂停会稍后开始计时）。
/// StepNumber 在普通计划中为本轮步骤序号（1..TotalSteps，RANDOM 组内按本次实际执行顺序编号），
/// 在循环计划中为累计执行第几条命令（持续递增）；TotalSteps 为计划中的可执行步骤总数（每轮固定）。
/// </summary>
public sealed record MacroProgress(
    int StepNumber,
    int TotalSteps,
    MacroStep Step,
    MacroPhase Phase,
    int DelayMs);
