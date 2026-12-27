namespace CmdForTest.Core;

/// <summary>右侧表格中的一行原始输入（全部保留为字符串，便于精确定位空白/格式错误）。</summary>
public sealed record MacroRowData
{
    /// <summary>界面上的行号，从 1 开始，用于错误提示。</summary>
    public int RowNumber { get; init; }
    public string Id { get; init; } = string.Empty;
    public string Command { get; init; } = string.Empty;
    public string Min { get; init; } = string.Empty;
    public string Max { get; init; } = string.Empty;
    public string Next { get; init; } = string.Empty;
}

/// <summary>与界面列对应的字段名，用于拼接可读的错误信息（随当前语言切换）。</summary>
public static class MacroField
{
    public static string Id => UiText.Pick("编号", "ID");
    public static string Command => UiText.Pick("命令字符串", "Command String");
    public static string Min => UiText.Pick("最小等待", "Min Wait");
    public static string Max => UiText.Pick("最大等待", "Max Wait");
    public static string Next => UiText.Pick("下一个编号", "Next ID");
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
/// 通过校验后的一个执行步骤。MinMs/MaxMs 为应用空白默认值（1000 ms）后的实际等待范围。
/// NextId 为应用空白默认值后的“下一个编号”：
///  - 正编号步骤：空白时按当前 Id + 1；空白且无后继/超出范围时为 -1；
///  - 编号 0 步骤：不读取“下一个编号”列，按表格顺序串联（后面还有编号 0 步骤时 NextId 为 0；
///    最后一条编号 0 步骤之后若存在正编号步骤，则 NextId 为正编号起点，否则为 -1）。
/// ResolvedNextId 为实际跳转的目标编号（缺失编号按回落规则解析后的结果；编号 0 步骤为 0、正编号起点或 -1），-1 表示结束（IsLast）。
/// NextStepIndex 为实际后继步骤在 Steps 中的 0 起始下标（-1 表示结束）；由于多个编号 0 步骤的 Id 均为 0，
/// Runner 使用 NextStepIndex 定位后继。
/// 存在循环时，ResolvedNextId / NextStepIndex 可以指回 Steps 中已经走过的步骤。
/// </summary>
public sealed record MacroStep(
    int RowNumber,
    int Id,
    string Command,
    int MinMs,
    int MaxMs,
    int NextId,
    int ResolvedNextId,
    bool IsLast,
    int NextStepIndex);

/// <summary>
/// 完整的执行计划。Steps 为从起点沿后继首次可达的全部不重复步骤（按首次到达顺序）：
/// 先是全部命令非空的编号 0 行（按表格顺序，每行一个步骤，Id 均为 0），随后是可达的正编号步骤。
/// 同一正编号的重复行只取最靠上的一行进入计划，其余同编号行不会出现在 Steps 中，并列入 UnreferencedRowNumbers；
/// 编号 0 且命令空白的占位行同样不会出现在 Steps 中，并列入 UnreferencedRowNumbers。
/// IsLooping 为 true 表示某一步的后继指回了已到达的步骤（包括通过“下一个编号 0”回到编号 0 步骤），
/// 运行时将循环执行直到用户停止；否则按顺序执行到 IsLast 的步骤后正常结束。
/// </summary>
public sealed record ExecutionPlan(
    IReadOnlyList<MacroStep> Steps,
    IReadOnlyList<int> UnreferencedRowNumbers,
    bool IsLooping = false);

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
/// StepNumber 在普通计划中为本轮步骤序号（1..TotalSteps），在循环计划中为累计执行第几条命令（持续递增）。
/// </summary>
public sealed record MacroProgress(
    int StepNumber,
    int TotalSteps,
    MacroStep Step,
    MacroPhase Phase,
    int DelayMs);
