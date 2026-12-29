using System.Globalization;

namespace CmdForTest.Core;

/// <summary>
/// 校验右侧输入的步骤并生成执行计划。
///
/// 执行语义：
///  1. 顺序执行：从表格第 1 行起逐行向下执行，没有命令编号。
///     命令行非空的行是可执行步骤，按 [最小等待, 最大等待] 随机等待后继续下一行。
///     命令行留空的行是标记/占位行：直接跳过，不校验等待、不执行，计入未执行行。
///  2. 跳转关键字：只允许留空（普通行）、RANDOM、_LOOP、GOTO_LOOP（去除首尾空白后不区分大小写）；
///     其他任何字符串都作为无效关键字报错。关键字列不能同时填写两个关键字。
///  3. 循环（_LOOP / GOTO_LOOP）：
///     - 跳转关键字为 _LOOP 的行标记循环起始行，跳转关键字为 GOTO_LOOP 的行标记循环回跳行；
///     - 两者必须成对出现、各只能出现一次，且 _LOOP 必须位于 GOTO_LOOP 之前，否则报错；
///     - 第 1 行到 _LOOP 行之前的行按顺序只执行一次；从 _LOOP 行开始，依次执行到 GOTO_LOOP 行（含两端）
///       形成循环体；GOTO_LOOP 行的命令（如有）执行并等待后，下一次回到 _LOOP 行继续循环，
///       直到用户点击停止或按 Esc；
///     - _LOOP / GOTO_LOOP 行的命令可以留空：此时该行只是纯控制标记行（不执行命令、不校验等待），
///       循环从 _LOOP 之后的第一条可执行命令开始、在 GOTO_LOOP 之前最后一条可执行命令执行后回到循环起点；
///     - 循环体内必须至少有一条可执行命令，否则作为全局错误报错；
///     - GOTO_LOOP 之后的行不可达：不执行、不校验等待，但关键字的白名单/成对/重复等结构规则仍对整个表格校验。
///  4. RANDOM 随机组：跳转关键字为 RANDOM（不区分大小写）的行属于随机组；表格中连续若干行都为 RANDOM 时组成同一个随机组。
///     运行时每次到达该组，组内各命令按随机顺序各执行一次（一组 N 条命令执行 N 次，顺序随机），
///     然后继续执行组后面的行（循环再次到达该组时重新随机）。RANDOM 行的命令不能为空。
///  5. 等待时间：可执行步骤的最小等待/最大等待空白时均按 1000 ms 处理；显式填写时必须为不小于 0 的整数，
///     且最大等待不能小于最小等待。纯标记/空白占位行（命令留空）与 GOTO_LOOP 之后不可达的行不校验等待。
///  6. 校验范围与顺序：先校验结构规则（跳转关键字白名单、_LOOP / GOTO_LOOP 配对/重复/顺序、RANDOM 行命令非空），
///     结构错误按行号排序并优先返回；再校验执行计划内可达可执行步骤的等待时间；然后检查循环体内是否有可执行命令；
///     最后展开执行步骤。
/// </summary>
public static class MacroPlanner
{
    /// <summary>最小/最大等待留空时使用的默认值：1000 ms（1 秒）。</summary>
    public const int DefaultWaitMs = 1000;

    /// <summary>随机组保留字：跳转关键字为该值（不区分大小写）的行属于 RANDOM 随机组。</summary>
    public const string RandomKeyword = "RANDOM";

    /// <summary>循环起始行关键字：标记循环从该行开始（不区分大小写）。</summary>
    public const string LoopStartKeyword = "_LOOP";

    /// <summary>循环回跳行关键字：该行命令执行并等待后跳回 _LOOP 行继续循环（不区分大小写）。</summary>
    public const string LoopEndKeyword = "GOTO_LOOP";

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
                    MacroField.MacroSteps,
                    T("至少需要一条命令，请先添加命令行", "At least one command is required; add a step first")),
            });
        }

        var errors = new List<ValidationIssue>();
        var parsed = new List<ParsedRow>(rows.Count);
        var loopStartIndexes = new List<int>();
        var loopEndIndexes = new List<int>();

        // ---------- 第一遍：分类，并校验跳转关键字白名单 / RANDOM 行 ----------
        for (int i = 0; i < rows.Count; i++)
        {
            MacroRowData row = rows[i];
            string command = (row.Command ?? string.Empty).Trim();
            string min = row.Min ?? string.Empty;
            string max = row.Max ?? string.Empty;
            string keyword = (row.Keyword ?? string.Empty).Trim();

            KeywordKind keywordKind = KeywordKind.Normal;
            if (keyword.Length > 0)
            {
                if (keyword.Equals(RandomKeyword, StringComparison.OrdinalIgnoreCase))
                {
                    keywordKind = KeywordKind.Random;
                }
                else if (keyword.Equals(LoopStartKeyword, StringComparison.OrdinalIgnoreCase))
                {
                    keywordKind = KeywordKind.LoopStart;
                    loopStartIndexes.Add(i);
                }
                else if (keyword.Equals(LoopEndKeyword, StringComparison.OrdinalIgnoreCase))
                {
                    keywordKind = KeywordKind.LoopEnd;
                    loopEndIndexes.Add(i);
                }
                else
                {
                    errors.Add(new ValidationIssue(
                        row.RowNumber,
                        MacroField.Keyword,
                        T(
                            $"无效的跳转关键字“{Shorten(keyword)}”：只允许 RANDOM、_LOOP、GOTO_LOOP（留空表示普通行）",
                            $"Invalid jump keyword \"{Shorten(keyword)}\": only RANDOM, _LOOP, and GOTO_LOOP are allowed (leave blank for a normal row)")));
                }
            }

            if (keywordKind == KeywordKind.Random && command.Length == 0)
            {
                errors.Add(new ValidationIssue(
                    row.RowNumber,
                    MacroField.Command,
                    T("RANDOM 行的命令字符串不能为空", "A RANDOM row must have a non-blank command")));
            }

            parsed.Add(new ParsedRow(row.RowNumber, command, min, max, keyword, keywordKind));
        }

        // ---------- 第二遍：_LOOP / GOTO_LOOP 的重复、成对与顺序检查 ----------
        if (loopStartIndexes.Count > 1)
        {
            int firstRow = parsed[loopStartIndexes[0]].RowNumber;
            for (int k = 1; k < loopStartIndexes.Count; k++)
            {
                errors.Add(new ValidationIssue(
                    parsed[loopStartIndexes[k]].RowNumber,
                    MacroField.Keyword,
                    T(
                        $"跳转关键字“_LOOP”重复（第 {firstRow} 行已使用，只能出现一次）",
                        $"Jump keyword \"_LOOP\" is duplicated (already used on row {firstRow}; it can appear only once)")));
            }
        }

        if (loopEndIndexes.Count > 1)
        {
            int firstRow = parsed[loopEndIndexes[0]].RowNumber;
            for (int k = 1; k < loopEndIndexes.Count; k++)
            {
                errors.Add(new ValidationIssue(
                    parsed[loopEndIndexes[k]].RowNumber,
                    MacroField.Keyword,
                    T(
                        $"跳转关键字“GOTO_LOOP”重复（第 {firstRow} 行已使用，只能出现一次）",
                        $"Jump keyword \"GOTO_LOOP\" is duplicated (already used on row {firstRow}; it can appear only once)")));
            }
        }

        if (loopStartIndexes.Count == 0 && loopEndIndexes.Count > 0)
        {
            errors.Add(new ValidationIssue(
                parsed[loopEndIndexes[0]].RowNumber,
                MacroField.Keyword,
                T(
                    "跳转关键字“GOTO_LOOP”缺少配对的“_LOOP”行（两者必须成对出现）",
                    "Jump keyword \"GOTO_LOOP\" has no matching \"_LOOP\" row (they must be used as a pair)")));
        }
        else if (loopEndIndexes.Count == 0 && loopStartIndexes.Count > 0)
        {
            errors.Add(new ValidationIssue(
                parsed[loopStartIndexes[0]].RowNumber,
                MacroField.Keyword,
                T(
                    "跳转关键字“_LOOP”缺少配对的“GOTO_LOOP”行（两者必须成对出现）",
                    "Jump keyword \"_LOOP\" has no matching \"GOTO_LOOP\" row (they must be used as a pair)")));
        }
        else if (loopStartIndexes.Count > 0 && loopEndIndexes.Count > 0 && loopStartIndexes[0] > loopEndIndexes[0])
        {
            errors.Add(new ValidationIssue(
                parsed[loopStartIndexes[0]].RowNumber,
                MacroField.Keyword,
                T(
                    $"跳转关键字“_LOOP”必须位于“GOTO_LOOP”之前（“GOTO_LOOP”在第 {parsed[loopEndIndexes[0]].RowNumber} 行）",
                    $"Jump keyword \"_LOOP\" must appear before \"GOTO_LOOP\" (\"GOTO_LOOP\" is on row {parsed[loopEndIndexes[0]].RowNumber})")));
        }

        if (errors.Count > 0)
        {
            return PlanResult.Fail(SortByRow(errors));
        }

        // 结构检查通过后，_LOOP / GOTO_LOOP 要么都不存在，要么各恰好一条且 _LOOP 在前。
        bool hasLoop = loopStartIndexes.Count == 1 && loopEndIndexes.Count == 1;
        int loopStartRowIndex = hasLoop ? loopStartIndexes[0] : -1;
        int loopEndRowIndex = hasLoop ? loopEndIndexes[0] : -1;

        // ---------- 第三遍：分类并构建“块”（单个非 RANDOM 行；或连续 RANDOM 行组成的一个随机组） ----------
        var kinds = new ParsedRowKind[rows.Count];
        for (int i = 0; i < rows.Count; i++)
        {
            ParsedRow row = parsed[i];
            if (row.KeywordKind == KeywordKind.Random)
            {
                kinds[i] = ParsedRowKind.Random;
            }
            else if (row.Command.Length > 0)
            {
                kinds[i] = ParsedRowKind.Command;
            }
            else
            {
                kinds[i] = ParsedRowKind.Marker;
            }
        }

        var blocks = new List<Block>();
        var blockOfRow = new int[rows.Count];
        for (int i = 0; i < rows.Count;)
        {
            if (kinds[i] == ParsedRowKind.Random)
            {
                int j = i;
                while (j + 1 < rows.Count && kinds[j + 1] == ParsedRowKind.Random)
                {
                    j++;
                }

                int[] members = new int[j - i + 1];
                for (int k = 0; k < members.Length; k++)
                {
                    members[k] = i + k;
                    blockOfRow[i + k] = blocks.Count;
                }

                blocks.Add(new Block(IsRandom: true, RowIndexes: members));
                i = j + 1;
            }
            else
            {
                blockOfRow[i] = blocks.Count;
                blocks.Add(new Block(IsRandom: false, RowIndexes: new[] { i }));
                i++;
            }
        }

        int loopStartBlock = hasLoop ? blockOfRow[loopStartRowIndex] : -1;
        int loopEndBlock = hasLoop ? blockOfRow[loopEndRowIndex] : -1;

        // 非循环：每个块顺序进入下一个块；循环：GOTO_LOOP 所在块执行完后跳回 _LOOP 所在块，
        // GOTO_LOOP 之后的块从此不可达。
        int[] successors = new int[blocks.Count];
        for (int b = 0; b < blocks.Count; b++)
        {
            if (hasLoop && b == loopEndBlock)
            {
                successors[b] = loopStartBlock;
            }
            else
            {
                successors[b] = b + 1 < blocks.Count ? b + 1 : -1;
            }
        }

        // ---------- 第四遍：从第 1 行所在的块开始沿唯一的后继前进，得到可达路径并检测循环 ----------
        var visitedAt = new int[blocks.Count];
        Array.Fill(visitedAt, -1);
        var path = new List<int>();
        bool isLooping = false;
        int loopEntryPos = -1;
        int current = 0;
        while (current != -1)
        {
            if (visitedAt[current] != -1)
            {
                isLooping = true;
                loopEntryPos = visitedAt[current];
                break;
            }

            visitedAt[current] = path.Count;
            path.Add(current);
            current = successors[current];
        }

        // ---------- 第五遍：校验可达可执行步骤的等待时间 ----------
        var minByRow = new int?[rows.Count];
        var maxByRow = new int?[rows.Count];
        foreach (int blockIndex in path)
        {
            foreach (int rowIndex in blocks[blockIndex].RowIndexes)
            {
                if (!IsExecutable(kinds[rowIndex]))
                {
                    continue;
                }

                ParsedRow row = parsed[rowIndex];
                int? min = ParseWait(row.Min, row.RowNumber, MacroField.Min, T("最小等待时间", "Min wait"), errors);
                int? max = ParseWait(row.Max, row.RowNumber, MacroField.Max, T("最大等待时间", "Max wait"), errors);

                if (min.HasValue && max.HasValue && max.Value < min.Value)
                {
                    errors.Add(new ValidationIssue(
                        row.RowNumber,
                        MacroField.Max,
                        T(
                            $"最大等待（{max.Value}）不能小于最小等待（{min.Value}）",
                            $"Max wait ({max.Value}) cannot be less than min wait ({min.Value})")));
                }

                minByRow[rowIndex] = min;
                maxByRow[rowIndex] = max;
            }
        }

        if (errors.Count > 0)
        {
            return PlanResult.Fail(SortByRow(errors));
        }

        // ---------- 第六遍：循环体内必须至少有一条可执行命令 ----------
        if (hasLoop)
        {
            bool loopHasStep = false;
            for (int i = loopStartRowIndex; i <= loopEndRowIndex && !loopHasStep; i++)
            {
                if (IsExecutable(kinds[i]))
                {
                    loopHasStep = true;
                }
            }

            if (!loopHasStep)
            {
                int startRow = parsed[loopStartRowIndex].RowNumber;
                int endRow = parsed[loopEndRowIndex].RowNumber;
                return PlanResult.Fail(new[]
                {
                    new ValidationIssue(
                        null,
                        MacroField.Keyword,
                        T(
                            $"循环（第 {startRow} 行 _LOOP 至第 {endRow} 行 GOTO_LOOP）内没有任何可执行命令",
                            $"The loop (row {startRow} _LOOP to row {endRow} GOTO_LOOP) has no executable command")),
                });
            }
        }

        // ---------- 第七遍：按路径展开为可执行步骤 ----------
        var steps = new List<MacroStep>();
        var firstStepOfBlock = new int[blocks.Count];
        Array.Fill(firstStepOfBlock, -1);
        var stepBlockIndexes = new List<int>();
        int nextGroupId = 0;

        foreach (int blockIndex in path)
        {
            Block block = blocks[blockIndex];
            int groupId = block.IsRandom ? ++nextGroupId : 0;
            foreach (int rowIndex in block.RowIndexes)
            {
                if (!IsExecutable(kinds[rowIndex]))
                {
                    continue;
                }

                if (firstStepOfBlock[blockIndex] == -1)
                {
                    firstStepOfBlock[blockIndex] = steps.Count;
                }

                ParsedRow row = parsed[rowIndex];
                steps.Add(new MacroStep(
                    row.RowNumber,
                    row.Command,
                    minByRow[rowIndex]!.Value,
                    maxByRow[rowIndex]!.Value,
                    IsLast: false,
                    NextStepIndex: 0,
                    RandomGroupId: groupId));
                stepBlockIndexes.Add(blockIndex);
            }
        }

        if (steps.Count == 0)
        {
            return PlanResult.Fail(new[]
            {
                new ValidationIssue(
                    null,
                    MacroField.MacroSteps,
                    T("没有可执行的步骤：请至少填写一条非空命令", "No executable steps: enter at least one non-blank command")),
            });
        }

        // 每个块离开后要进入的步骤下标：沿后继跳过不产生步骤的块（空白占位、_LOOP / GOTO_LOOP 纯标记行），
        // 找到第一个有可执行步骤的块；走到末尾则为 -1（结束）。
        int ResolveExitStep(int successorBlock)
        {
            int b = successorBlock;
            int guard = 0;
            while (b != -1)
            {
                if (firstStepOfBlock[b] != -1)
                {
                    return firstStepOfBlock[b];
                }

                b = successors[b];
                guard++;
                if (guard > blocks.Count + 1)
                {
                    // 循环体内已保证至少有一条可执行命令，正常不会走到这里；防御性返回结束。
                    return -1;
                }
            }

            return -1;
        }

        var exitOfBlock = new int[blocks.Count];
        Array.Fill(exitOfBlock, -1);
        foreach (int blockIndex in path)
        {
            exitOfBlock[blockIndex] = ResolveExitStep(successors[blockIndex]);
        }

        for (int i = 0; i < steps.Count; i++)
        {
            int exit = exitOfBlock[stepBlockIndexes[i]];
            steps[i] = steps[i] with { NextStepIndex = exit, IsLast = exit == -1 };
        }

        var executedRows = new HashSet<int>(steps.Select(s => s.RowNumber));
        List<int> unexecutedRows = parsed
            .Where(p => !executedRows.Contains(p.RowNumber))
            .Select(p => p.RowNumber)
            .OrderBy(n => n)
            .ToList();

        return PlanResult.Ok(new ExecutionPlan(steps, unexecutedRows, isLooping));
    }

    private static bool IsExecutable(ParsedRowKind kind) =>
        kind is ParsedRowKind.Command or ParsedRowKind.Random;

    private static IReadOnlyList<ValidationIssue> SortByRow(List<ValidationIssue> errors) =>
        errors.OrderBy(e => e.RowNumber ?? int.MaxValue).ToList();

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

    private static string Shorten(string text) => text.Length <= 20 ? text : text[..20] + "…";

    private enum KeywordKind
    {
        Normal,
        Random,
        LoopStart,
        LoopEnd,
    }

    private enum ParsedRowKind
    {
        Marker,
        Command,
        Random,
    }

    private sealed record ParsedRow(
        int RowNumber,
        string Command,
        string Min,
        string Max,
        string Keyword,
        KeywordKind KeywordKind);

    private sealed record Block(bool IsRandom, int[] RowIndexes);
}
