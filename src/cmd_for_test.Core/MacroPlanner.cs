using System.Globalization;

namespace CmdForTest.Core;

/// <summary>
/// 校验右侧输入的步骤并生成执行计划。
///
/// 执行语义：
///  1. 起点：编号从 1 开始执行，优先编号 1；若不存在编号 1，则取大于等于 1 的最小可用编号。
///     编号 0 不参与执行（默认行编号为 0，只会被视为未引用行）。
///  2. 后继：执行“下一个编号”指定的编号；若该编号不存在，则自动跳到“大于当前编号的最小可用编号”。
///  3. 结束：当前步骤的“下一个编号”为 -1。若其指向的编号缺失、且后面没有更大的编号，则报错。
///  4. 只校验“从起点沿下一个编号可达”的命令组；未引用的行不执行，其命令/等待/下一个编号允许空白。
///     但所有行的编号都必须是非负整数且全局唯一。
///  5. 允许循环：后继指回已走过的编号（包括指向自己）时，生成循环计划并持续执行，直到用户停止（停止 / Esc）。
///     循环引用不再视为校验错误。
/// </summary>
public static class MacroPlanner
{
    public static PlanResult Build(IReadOnlyList<MacroRowData> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);

        if (rows.Count == 0)
        {
            return PlanResult.Fail(new[]
            {
                new ValidationIssue(null, "宏步骤", "至少需要一条命令，请先添加步骤"),
            });
        }

        var errors = new List<ValidationIssue>();

        // ---------- 第一遍：全局校验编号列 ----------
        var parsed = new List<ParsedRow>(rows.Count);
        foreach (var row in rows)
        {
            string rawId = (row.Id ?? string.Empty).Trim();
            if (rawId.Length == 0)
            {
                errors.Add(new ValidationIssue(row.RowNumber, MacroField.Id, "编号不能为空"));
                continue;
            }

            if (!int.TryParse(rawId, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
            {
                errors.Add(new ValidationIssue(row.RowNumber, MacroField.Id, $"编号必须是整数（当前为“{Shorten(rawId)}”）"));
                continue;
            }

            if (id < 0)
            {
                errors.Add(new ValidationIssue(row.RowNumber, MacroField.Id, $"编号必须大于或等于 0（当前为 {id}）"));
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

        // 重复编号：全局检查（即使某行不会被执行，也不允许编号歧义）
        foreach (var group in parsed.GroupBy(p => p.Id).Where(g => g.Count() > 1).OrderBy(g => g.Key))
        {
            string rowList = string.Join("、", group.Select(p => $"第 {p.RowNumber} 行"));
            errors.Add(new ValidationIssue(null, MacroField.Id, $"编号 {group.Key} 重复：{rowList}"));
        }

        if (errors.Count > 0)
        {
            return PlanResult.Fail(errors);
        }

        // ---------- 第二遍：从编号 1 开始沿“下一个编号”遍历“计划执行的命令组” ----------
        // 编号 0 保留为默认占位行，不进入可执行映射，也不会被选为起点或后继。
        var executableRows = parsed.Where(p => p.Id >= 1).ToList();
        if (executableRows.Count == 0)
        {
            errors.Add(new ValidationIssue(
                null,
                MacroField.Id,
                "没有可执行的步骤：编号需从 1 开始（编号 0 不会执行）"));
            return PlanResult.Fail(errors);
        }

        var map = executableRows.ToDictionary(p => p.Id);
        int startId = map.ContainsKey(1) ? 1 : map.Keys.Min();
        int currentId = startId;

        var visited = new HashSet<int>();
        var steps = new List<MacroStep>();
        bool isLooping = false;

        while (true)
        {
            ParsedRow row = map[currentId];
            visited.Add(currentId);

            int errorsBeforeRow = errors.Count;

            string command = row.Command.Trim();
            if (command.Length == 0)
            {
                errors.Add(new ValidationIssue(row.RowNumber, MacroField.Command, "不能为空"));
            }

            int? min = ParseWait(row.Min, row.RowNumber, MacroField.Min, "最小等待时间", errors);
            int? max = ParseWait(row.Max, row.RowNumber, MacroField.Max, "最大等待时间", errors);

            if (min.HasValue && max.HasValue && max.Value < min.Value)
            {
                errors.Add(new ValidationIssue(
                    row.RowNumber,
                    MacroField.Max,
                    $"最大等待（{max.Value}）不能小于最小等待（{min.Value}）"));
            }

            int? next = ParseNext(row.Next, row.RowNumber, errors);
            bool rowValid = errors.Count == errorsBeforeRow;
            bool isLast = next == -1;

            // 解析“下一个编号”的实际跳转目标；缺失时回落到大于当前编号的最小可用编号。
            int resolvedNextId = -1;
            bool nextResolved = isLast;
            if (next.HasValue && !isLast)
            {
                if (TryResolveNext(currentId, next.Value, map, out int targetId))
                {
                    resolvedNextId = targetId;
                    nextResolved = true;
                }
                else
                {
                    errors.Add(new ValidationIssue(
                        row.RowNumber,
                        MacroField.Next,
                        $"编号 {next.Value} 不存在，且没有比编号 {currentId} 更大的可用编号可继续"));
                }
            }

            if (rowValid && next.HasValue && nextResolved)
            {
                steps.Add(new MacroStep(
                    row.RowNumber,
                    row.Id,
                    command,
                    min!.Value,
                    max!.Value,
                    next!.Value,
                    resolvedNextId,
                    isLast));
            }

            // “下一个编号”本身非法，或缺失且无可用回落目标时，无法可靠地继续遍历。
            if (!next.HasValue || !nextResolved)
            {
                break;
            }

            if (isLast)
            {
                break;
            }

            // 后继指回已走过的编号：允许循环执行，不再作为校验错误。
            // 已走过的步骤即全部可达步骤，后续由运行器沿 ResolvedNextId 反复执行直到停止。
            if (visited.Contains(resolvedNextId))
            {
                isLooping = true;
                break;
            }

            currentId = resolvedNextId;
        }

        // 编号 0 的行永不执行，因此始终算作未引用行。
        List<int> unreferencedRows = parsed
            .Where(p => p.Id == 0 || !visited.Contains(p.Id))
            .Select(p => p.RowNumber)
            .OrderBy(n => n)
            .ToList();

        if (errors.Count > 0)
        {
            return PlanResult.Fail(errors);
        }

        if (steps.Count == 0)
        {
            return PlanResult.Fail(new[]
            {
                new ValidationIssue(null, "宏步骤", "执行计划为空"),
            });
        }

        return PlanResult.Ok(new ExecutionPlan(steps, unreferencedRows, isLooping));
    }

    /// <summary>
    /// “下一个编号”指向的编号存在则直接跳转；不存在则取“大于当前编号的最小可用编号”。
    /// map 仅包含大于等于 1 的可执行行，因此编号 0 不会成为目标。
    /// </summary>
    private static bool TryResolveNext(int currentId, int nextId, IReadOnlyDictionary<int, ParsedRow> map, out int targetId)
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
            errors.Add(new ValidationIssue(rowNumber, field, "不能为空"));
            return null;
        }

        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
        {
            errors.Add(new ValidationIssue(rowNumber, field, $"{label}必须是整数（当前为“{Shorten(text)}”）"));
            return null;
        }

        if (value < 0)
        {
            errors.Add(new ValidationIssue(rowNumber, field, $"{label}不能小于 0（当前为 {value}）"));
            return null;
        }

        return value;
    }

    private static int? ParseNext(string raw, int rowNumber, List<ValidationIssue> errors)
    {
        string text = raw.Trim();
        if (text.Length == 0)
        {
            errors.Add(new ValidationIssue(rowNumber, MacroField.Next, "不能为空（-1 表示结束）"));
            return null;
        }

        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
        {
            errors.Add(new ValidationIssue(rowNumber, MacroField.Next, $"必须是整数（-1 表示结束，当前为“{Shorten(text)}”）"));
            return null;
        }

        if (value == 0)
        {
            errors.Add(new ValidationIssue(rowNumber, MacroField.Next, "不能为 0：编号从 1 开始执行，-1 表示结束"));
            return null;
        }

        if (value < -1)
        {
            errors.Add(new ValidationIssue(rowNumber, MacroField.Next, $"只能为 -1（结束）或不小于 1 的编号（当前为 {value}）"));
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
}
