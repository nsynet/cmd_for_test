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

/// <summary>与界面列对应的字段名，用于拼接可读的错误信息。</summary>
public static class MacroField
{
    public const string Id = "编号";
    public const string Command = "命令字符串";
    public const string Min = "最小等待";
    public const string Max = "最大等待";
    public const string Next = "下一个编号";
}

/// <summary>一条校验问题。RowNumber 为 null 表示不属于某一行的全局问题（如重复编号）。</summary>
public sealed record ValidationIssue(int? RowNumber, string Field, string Message)
{
    public string Display =>
        RowNumber is int row
            ? $"第 {row} 行 · {Field}：{Message}"
            : $"{Field}：{Message}";
}

/// <summary>
/// 通过校验后的一个执行步骤。
/// NextId 为界面填写的“下一个编号”原值；ResolvedNextId 为校验后实际跳转的目标编号
/// （缺失编号按回落规则解析后的结果），-1 表示结束（IsLast）。
/// 存在循环时，ResolvedNextId 可以指回 Steps 中已经走过的步骤。
/// </summary>
public sealed record MacroStep(
    int RowNumber,
    int Id,
    string Command,
    int MinMs,
    int MaxMs,
    int NextId,
    int ResolvedNextId,
    bool IsLast);

/// <summary>
/// 完整的执行计划。Steps 为从起点沿“下一个编号”首次可达的全部不重复步骤（按首次到达顺序）。
/// IsLooping 为 true 表示某一步的后继指回了已到达的步骤，运行时将循环执行直到用户停止；
/// 否则按顺序执行到 IsLast 的步骤后正常结束。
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
/// 执行进度：先进入 Executing，命令结束后进入 Waiting（DelayMs 为本次实际随机等待）。
/// StepNumber 在普通计划中为本轮步骤序号（1..TotalSteps），在循环计划中为累计执行第几条命令（持续递增）。
/// </summary>
public sealed record MacroProgress(
    int StepNumber,
    int TotalSteps,
    MacroStep Step,
    MacroPhase Phase,
    int DelayMs);
