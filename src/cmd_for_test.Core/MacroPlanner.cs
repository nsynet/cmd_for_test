using System.Globalization;

namespace CmdForTest.Core;

/// <summary>
/// 校验右侧输入的步骤并生成执行计划。
///
/// 执行语义：
///  1. 编号 0（含空白编号）：编号 0 的步骤最先执行，且全部按表格顺序依次执行。
///     - 命令字符串非空的编号 0 行是可执行步骤，按表格从上到下的顺序串联执行；
///       这些行不按“下一个编号”跳转，该列不校验、不影响执行，等待时间仍按规则校验并生效。
///     - 命令字符串空白（或纯空格）的编号 0 行视为占位行，直接跳过、不校验，计为未引用行。
///  2. 正编号（>= 1）：编号 0 的步骤（若有）执行完后，若存在正编号步骤，则优先从编号 1 开始；
///     若不存在编号 1，则取大于等于 1 的最小可用正编号。
///     相同正编号可以出现多行，只有表格中最靠上（行号最小）的一行作为该编号的执行步骤；
///     其余同编号行直接跳过并计为未执行，不报重复编号错误。
///  3. 后继（正编号步骤）：执行“下一个编号”指定的编号。
///     - “下一个编号”空白时，默认按“当前编号 + 1”作为目标编号；
///     - 若目标编号不存在，则自动跳到“大于当前编号的最小可用正编号”；
///     - 指定的编号为 0 且存在可执行的编号 0 步骤时，回到第一条编号 0 步骤（再次按顺序执行编号 0 步骤，
///       然后回到正编号起点，可形成循环）；
///     - 若目标编号不存在且后面没有更大的可用正编号：空白默认时视为正常结束；显式填写时则报错。
///  4. 结束：正编号步骤的“下一个编号”为 -1；或“下一个编号”空白且后面没有更大的可用正编号时自动结束；
///     只有编号 0 步骤时，最后一条编号 0 步骤执行完自动结束；
///     显式填写的缺失编号不会自动结束。
///  5. 等待时间：最小等待/最大等待空白时均按 1000 ms 处理；显式填写时必须为不小于 0 的整数，
///     且最大等待不能小于最小等待。
///  6. 只校验“计划内可达”的步骤；未引用的正编号行、编号 0 空白占位行、命令编号为 -1 的跳过行以及同编号被跳过的
///     重复正编号行不执行，其命令/等待/下一个编号允许空白或不合法。所有行的编号都必须为空白、-1（表示跳过）
///     或非负整数；-1 不是可执行编号，也不是后继目标（“下一个编号”列的 -1 仍表示结束）。
///  7. 允许循环：后继指回已走过的步骤（包括指向自己或通过“下一个编号 0”回到编号 0 步骤）时，
///     生成循环计划并持续执行，直到用户停止（停止 / Esc）。循环引用不再视为校验错误。
/// </summary>
public static class MacroPlanner
{
    /// <summary>最小/最大等待留空时使用的默认值：1000 ms（1 秒）。</summary>
    public const int DefaultWaitMs = 1000;

    private static string T(string chinese, string english) => UiText.Pick(chinese, english);

    public static PlanResult Build(IReadOnlyList<MacroRowData> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);

        if (rows.Count == 0)
        {
            return PlanResult.Fail(new[]
            {
                new ValidationIssue(
                    null,
                    T("宏步骤", "Macro Steps"),
                    T("至少需要一条命令，请先添加步骤", "At least one command is required; add a step first")),
            });
        }

        var errors = new List<ValidationIssue>();

        // ---------- 第一遍：全局校验编号列（空白按编号 0 处理；正编号允许重复） ----------
        var parsed = new List<ParsedRow>(rows.Count);
        foreach (var row in rows)
        {
            string rawId = (row.Id ?? string.Empty).Trim();
            int id;
            if (rawId.Length == 0)
            {
                id = 0;
            }
            else if (!int.TryParse(rawId, NumberStyles.Integer, CultureInfo.InvariantCulture, out id))
            {
                errors.Add(new ValidationIssue(
                    row.RowNumber,
                    MacroField.Id,
                    T($"编号必须是整数（当前为“{Shorten(rawId)}”）", $"ID must be an integer (currently \"{Shorten(rawId)}\")")));
                continue;
            }
            else if (id < -1)
            {
                errors.Add(new ValidationIssue(
                    row.RowNumber,
                    MacroField.Id,
                    T(
                        $"编号必须大于或等于 -1（-1 表示跳过，当前为 {id}）",
                        $"ID must be greater than or equal to -1 (-1 skips the row; currently {id})")));
                continue;
            }

            parsed.Add(new ParsedRow(
                row.RowNumber,
                id,
                row.Command ?? string.Empty,
                row.Min ?? string.Empty,
                row.Max ?? string.Empty,
                row.Next ?? string.Empty));
        }

        if (errors.Count > 0)
        {
            return PlanResult.Fail(errors);
        }

        // ---------- 第二遍：分类 ----------
        // 编号 -1：表示跳过该行。完全不参与执行计划，不校验命令/等待/下一个编号，计为未引用行。
        // 编号 0（含空白编号）：
        //   - 命令非空的行全部作为可执行步骤，按表格顺序依次执行（不按“下一个编号”跳转）；
        //   - 命令空白的行是默认/占位行，直接跳过、不校验，计为未引用行。
        // 正编号（>= 1）重复时，按表格顺序只保留最靠上的一行作为该编号的执行行，其余同编号行跳过并计为未执行。
        var zeroRows = new List<ParsedRow>();
        var positiveMap = new Dictionary<int, ParsedRow>();
        foreach (ParsedRow row in parsed)
        {
            if (row.Id == -1)
            {
                continue;
            }

            if (row.Id == 0)
            {
                if (row.Command.Trim().Length > 0)
                {
                    zeroRows.Add(row);
                }
            }
            else if (!positiveMap.ContainsKey(row.Id))
            {
                positiveMap.Add(row.Id, row);
            }
        }

        if (zeroRows.Count == 0 && positiveMap.Count == 0)
        {
            errors.Add(new ValidationIssue(
                null,
                MacroField.Id,
                T(
                    "没有可执行的步骤：请至少填写一条非空命令（命令编号可为 0 或更大）",
                    "No executable steps: enter at least one non-blank command (command IDs may be 0 or higher)")));
            return PlanResult.Fail(errors);
        }

        int? positiveStartId = null;
        if (positiveMap.Count > 0)
        {
            positiveStartId = positiveMap.ContainsKey(1) ? 1 : positiveMap.Keys.Min();
        }

        // ---------- 第三遍：从起点沿后继遍历“计划执行的步骤” ----------
        // 起点：存在可执行的编号 0 步骤时从第一条编号 0 步骤开始（随后按表格顺序执行全部编号 0 步骤，
        // 再接正编号起点）；否则直接从正编号起点开始。
        PlanNode? current = zeroRows.Count > 0
            ? new PlanNode(IsZeroStep: true, Value: 0)
            : positiveStartId is int startId ? new PlanNode(IsZeroStep: false, Value: startId) : null;

        var visitedNodes = new HashSet<PlanNode>();
        var executedRows = new HashSet<int>();
        var pendingSteps = new List<PendingStep>();
        bool isLooping = false;

        while (current is PlanNode node)
        {
            // 后继指回已走过的步骤：允许循环执行，不再作为校验错误。
            if (!visitedNodes.Add(node))
            {
                isLooping = true;
                break;
            }

            ParsedRow row = node.IsZeroStep ? zeroRows[node.Value] : positiveMap[node.Value];
            executedRows.Add(row.RowNumber);
            int errorsBeforeRow = errors.Count;

            string command = row.Command.Trim();
            if (command.Length == 0)
            {
                // 只有正编号步骤可能走到这里：编号 0 空白命令行已在分类时作为占位行跳过。
                errors.Add(new ValidationIssue(row.RowNumber, MacroField.Command, T("不能为空", "Cannot be blank")));
            }

            int? min = ParseWait(
                row.Min,
                row.RowNumber,
                MacroField.Min,
                T("最小等待时间", "Min wait"),
                errors);
            int? max = ParseWait(
                row.Max,
                row.RowNumber,
                MacroField.Max,
                T("最大等待时间", "Max wait"),
                errors);

            if (min.HasValue && max.HasValue && max.Value < min.Value)
            {
                errors.Add(new ValidationIssue(
                    row.RowNumber,
                    MacroField.Max,
                    T(
                        $"最大等待（{max.Value}）不能小于最小等待（{min.Value}）",
                        $"Max wait ({max.Value}) cannot be less than min wait ({min.Value})")));
            }

            int nextId;
            int resolvedNextId;
            bool isLast;
            bool nextResolved;
            PlanNode? nextNode = null;

            if (node.IsZeroStep)
            {
                // 编号 0 的步骤不读取、不校验“下一个编号”列，只按表格顺序串联；
                // 最后一条编号 0 步骤之后，有正编号步骤则接正编号起点，否则正常结束。
                nextResolved = true;
                if (node.Value + 1 < zeroRows.Count)
                {
                    nextId = 0;
                    resolvedNextId = 0;
                    isLast = false;
                    nextNode = new PlanNode(IsZeroStep: true, Value: node.Value + 1);
                }
                else if (positiveStartId is int positiveStart)
                {
                    nextId = positiveStart;
                    resolvedNextId = positiveStart;
                    isLast = false;
                    nextNode = new PlanNode(IsZeroStep: false, Value: positiveStart);
                }
                else
                {
                    nextId = -1;
                    resolvedNextId = -1;
                    isLast = true;
                }
            }
            else
            {
                int currentId = node.Value;
                // 空白“下一个编号”默认继续“当前编号 + 1”；非空白仍按显式规则校验。
                bool nextBlank = row.Next.Trim().Length == 0;
                int? requestedNext = null;
                if (nextBlank)
                {
                    long defaultNext = (long)currentId + 1;
                    if (defaultNext <= int.MaxValue)
                    {
                        requestedNext = (int)defaultNext;
                    }
                }
                else
                {
                    requestedNext = ParseNext(row.Next, row.RowNumber, errors);
                }

                nextId = requestedNext ?? -1;
                resolvedNextId = -1;
                isLast = false;
                nextResolved = false;

                if (nextBlank)
                {
                    // 空白默认按“当前编号 + 1”继续；该编号不存在时回落到更大的最小可用正编号；
                    // 后面没有更大的可用编号时，空白默认视为在此步骤后正常结束（不报错）。
                    if (requestedNext.HasValue && TryResolvePositiveNext(currentId, requestedNext.Value, positiveMap, out int targetId))
                    {
                        resolvedNextId = targetId;
                        nextNode = new PlanNode(IsZeroStep: false, Value: targetId);
                        nextResolved = true;
                    }
                    else
                    {
                        isLast = true;
                        resolvedNextId = -1;
                        nextResolved = true;
                    }
                }
                else if (requestedNext == -1)
                {
                    isLast = true;
                    resolvedNextId = -1;
                    nextResolved = true;
                }
                else if (requestedNext.HasValue)
                {
                    int wanted = requestedNext.Value;
                    if (wanted == 0 && zeroRows.Count > 0)
                    {
                        // 正编号步骤显式填写 0：回到第一条可执行的编号 0 步骤。
                        resolvedNextId = 0;
                        nextNode = new PlanNode(IsZeroStep: true, Value: 0);
                        nextResolved = true;
                    }
                    else if (TryResolvePositiveNext(currentId, wanted, positiveMap, out int targetId))
                    {
                        resolvedNextId = targetId;
                        nextNode = new PlanNode(IsZeroStep: false, Value: targetId);
                        nextResolved = true;
                    }
                    else
                    {
                        errors.Add(new ValidationIssue(
                            row.RowNumber,
                            MacroField.Next,
                            T(
                                $"编号 {wanted} 不存在，且没有比编号 {currentId} 更大的可用编号可继续",
                                $"ID {wanted} does not exist, and there is no available ID greater than {currentId} to continue")));
                    }
                }
            }

            bool rowValid = errors.Count == errorsBeforeRow;
            if (rowValid && nextResolved)
            {
                pendingSteps.Add(new PendingStep(
                    node,
                    row.RowNumber,
                    row.Id,
                    command,
                    min!.Value,
                    max!.Value,
                    nextId,
                    resolvedNextId,
                    isLast,
                    nextNode));
            }

            // “下一个编号”本身非法，或显式编号缺失且无可用回落目标时，无法可靠地继续遍历。
            if (!nextResolved)
            {
                break;
            }

            if (isLast)
            {
                break;
            }

            current = nextNode;
        }

        // 未执行的行：命令编号为 -1 的跳过行、编号 0 空白命令占位行、不可达的正编号行，以及同正编号但被跳过的重复行，均列为未执行。
        List<int> unreferencedRows = parsed
            .Where(p => !executedRows.Contains(p.RowNumber))
            .Select(p => p.RowNumber)
            .OrderBy(n => n)
            .ToList();

        if (errors.Count > 0)
        {
            return PlanResult.Fail(errors);
        }

        if (pendingSteps.Count == 0)
        {
            return PlanResult.Fail(new[]
            {
                new ValidationIssue(null, T("宏步骤", "Macro Steps"), T("执行计划为空", "Execution plan is empty")),
            });
        }

        var stepIndexByNode = new Dictionary<PlanNode, int>(pendingSteps.Count);
        for (int i = 0; i < pendingSteps.Count; i++)
        {
            stepIndexByNode[pendingSteps[i].Node] = i;
        }

        var steps = new List<MacroStep>(pendingSteps.Count);
        foreach (PendingStep pending in pendingSteps)
        {
            int nextStepIndex = -1;
            if (!pending.IsLast
                && pending.NextNode is PlanNode nextNode
                && stepIndexByNode.TryGetValue(nextNode, out int index))
            {
                nextStepIndex = index;
            }

            steps.Add(new MacroStep(
                pending.RowNumber,
                pending.Id,
                pending.Command,
                pending.MinMs,
                pending.MaxMs,
                pending.NextId,
                pending.ResolvedNextId,
                pending.IsLast,
                nextStepIndex));
        }

        return PlanResult.Ok(new ExecutionPlan(steps, unreferencedRows, isLooping));
    }

    /// <summary>
    /// 正编号步骤的“下一个编号”解析：目标正编号存在则直接跳转；不存在则取“大于当前编号的最小可用正编号”。
    /// map 仅包含 >= 1 的正编号；编号 0 的处理（跳回编号 0 步骤或按缺失编号回落）由调用方负责。
    /// </summary>
    private static bool TryResolvePositiveNext(int currentId, int nextId, IReadOnlyDictionary<int, ParsedRow> map, out int targetId)
    {
        if (map.ContainsKey(nextId))
        {
            targetId = nextId;
            return true;
        }

        int? candidate = null;
        foreach (int id in map.Keys)
        {
            if (id > currentId && (candidate is null || id < candidate.Value))
            {
                candidate = id;
            }
        }

        if (candidate.HasValue)
        {
            targetId = candidate.Value;
            return true;
        }

        targetId = 0;
        return false;
    }

    private static int? ParseWait(string raw, int rowNumber, string field, string label, List<ValidationIssue> errors)
    {
        string text = raw.Trim();
        if (text.Length == 0)
        {
            return DefaultWaitMs;
        }

        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
        {
            errors.Add(new ValidationIssue(
                rowNumber,
                field,
                T(
                    $"{label}必须是整数（当前为“{Shorten(text)}”）",
                    $"{label} must be an integer (currently \"{Shorten(text)}\")")));
            return null;
        }

        if (value < 0)
        {
            errors.Add(new ValidationIssue(
                rowNumber,
                field,
                T($"{label}不能小于 0（当前为 {value}）", $"{label} cannot be less than 0 (currently {value})")));
            return null;
        }

        return value;
    }

    private static int? ParseNext(string raw, int rowNumber, List<ValidationIssue> errors)
    {
        string text = raw.Trim();
        if (text.Length == 0)
        {
            errors.Add(new ValidationIssue(rowNumber, MacroField.Next, T("不能为空（-1 表示结束）", "Cannot be blank (-1 ends the macro)")));
            return null;
        }

        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
        {
            errors.Add(new ValidationIssue(
                rowNumber,
                MacroField.Next,
                T(
                    $"必须是整数（-1 表示结束，当前为“{Shorten(text)}”）",
                    $"Must be an integer (-1 ends the macro; currently \"{Shorten(text)}\")")));
            return null;
        }

        if (value < -1)
        {
            errors.Add(new ValidationIssue(
                rowNumber,
                MacroField.Next,
                T(
                    $"只能为 -1（结束）或不小于 0 的编号（当前为 {value}）",
                    $"Must be -1 (end) or an ID of at least 0 (currently {value})")));
            return null;
        }

        return value;
    }

    private static string Shorten(string text) => text.Length <= 20 ? text : text[..20] + "…";

    private sealed record ParsedRow(
        int RowNumber,
        int Id,
        string Command,
        string Min,
        string Max,
        string Next);

    /// <summary>遍历中的节点：编号 0 步骤以表格顺序下标 Value 区分；正编号步骤以编号 Value 区分。</summary>
    private readonly record struct PlanNode(bool IsZeroStep, int Value);

    private sealed record PendingStep(
        PlanNode Node,
        int RowNumber,
        int Id,
        string Command,
        int MinMs,
        int MaxMs,
        int NextId,
        int ResolvedNextId,
        bool IsLast,
        PlanNode? NextNode);
}
