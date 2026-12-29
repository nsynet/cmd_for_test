using System.Diagnostics;
using System.Text;
using CmdForTest.Core;

Console.OutputEncoding = Encoding.UTF8;

var tests = new List<(string Name, Func<Task> Run)>();
void Add(string name, Func<Task> run) => tests.Add((name, run));
void AddSync(string name, Action run) => tests.Add((name, () => { run(); return Task.CompletedTask; }));

static MacroRowData R(
    int row,
    string command = "echo x",
    string min = "",
    string max = "",
    string keyword = "") => new()
    {
        RowNumber = row,
        Command = command,
        Min = min,
        Max = max,
        Keyword = keyword,
    };

static void Assert(bool condition, string message)
{
    if (!condition)
    {
        throw new Exception(message);
    }
}

static void AssertEqual<T>(T expected, T actual, string label)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
    {
        throw new Exception($"{label}: 期望 [{expected}]，实际 [{actual}]");
    }
}

static void AssertSequenceEqual<T>(IEnumerable<T> expected, IEnumerable<T> actual, string label)
{
    var e = expected.ToList();
    var a = actual.ToList();
    if (!e.SequenceEqual(a))
    {
        throw new Exception($"{label}: 期望 [{string.Join(", ", e)}]，实际 [{string.Join(", ", a)}]");
    }
}

static async Task<TException> AssertThrowsAsync<TException>(Func<Task> action, string label)
    where TException : Exception
{
    try
    {
        await action();
    }
    catch (TException ex)
    {
        return ex;
    }

    throw new Exception($"{label}: 期望抛出 {typeof(TException).Name}，但没有抛出");
}

static TException AssertThrows<TException>(Action action, string label) where TException : Exception
{
    try
    {
        action();
    }
    catch (TException ex)
    {
        return ex;
    }

    throw new Exception($"{label}: 期望抛出 {typeof(TException).Name}，但没有抛出");
}

static string ReadLogShared(string path)
{
    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
    return reader.ReadToEnd();
}

static byte[] ReadBytesShared(string path)
{
    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    using var buffer = new MemoryStream();
    stream.CopyTo(buffer);
    return buffer.ToArray();
}

static string JoinErrors(PlanResult result) => string.Join(" | ", result.Errors.Select(e => e.Display));

// =====================================================================
// 校验 / 计划生成测试
// =====================================================================

AddSync("01 顺序执行：按表格顺序生成步骤，trim 命令，空白等待默认 1000", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "  echo A  ", "100", "200"),
        R(2, "echo B", "0", "0"),
        R(3, "echo C"),
    });

    Assert(result.IsValid && result.Plan is not null, "应该是有效计划：" + JoinErrors(result));
    var plan = result.Plan!;
    AssertSequenceEqual(new[] { 1, 2, 3 }, plan.Steps.Select(s => s.RowNumber), "行号顺序");
    AssertSequenceEqual(new[] { "echo A", "echo B", "echo C" }, plan.Steps.Select(s => s.Command), "命令文本（应 trim）");
    AssertSequenceEqual(new[] { 100, 0, 1000 }, plan.Steps.Select(s => s.MinMs), "Min");
    AssertSequenceEqual(new[] { 200, 0, 1000 }, plan.Steps.Select(s => s.MaxMs), "Max");
    AssertSequenceEqual(new[] { 1, 2, -1 }, plan.Steps.Select(s => s.NextStepIndex), "后继步骤下标");
    Assert(!plan.Steps[0].IsLast && !plan.Steps[1].IsLast && plan.Steps[2].IsLast, "只有最后一步 IsLast 为 true");
    AssertSequenceEqual(new[] { 0, 0, 0 }, plan.Steps.Select(s => s.RandomGroupId), "普通步骤不属于随机组");
    Assert(!plan.IsLooping, "普通顺序链不是循环计划");
    Assert(!plan.HasRandomGroups, "普通顺序链没有随机组");
    AssertEqual(0, plan.UnexecutedRowNumbers.Count, "未执行行数");
});

AddSync("02 空白占位行（命令与跳转关键字均空白）跳过：不执行、不校验等待、计入未执行行", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "", "bad", "bad"),
        R(2, "", "", ""),
        R(3, "  echo B  "),
        R(4, "echo C", "50", "60"),
        R(5, "", "x", "y"),
    });

    Assert(result.IsValid && result.Plan is not null, "占位行不校验等待：" + JoinErrors(result));
    var plan = result.Plan!;
    AssertSequenceEqual(new[] { 3, 4 }, plan.Steps.Select(s => s.RowNumber), "只执行有命令的行");
    AssertSequenceEqual(new[] { "echo B", "echo C" }, plan.Steps.Select(s => s.Command), "执行命令");
    AssertSequenceEqual(new[] { 50, 60 }, new[] { plan.Steps[1].MinMs, plan.Steps[1].MaxMs }, "第 4 行等待");
    AssertSequenceEqual(new[] { 1, 2, 5 }, plan.UnexecutedRowNumbers, "空白占位行计入未执行行");
    Assert(!plan.IsLooping, "非循环计划");
});

AddSync("03 跳转关键字白名单：只允许 RANDOM / _LOOP / GOTO_LOOP（trim、不区分大小写），其他字符串报错", () =>
{
    var invalid = MacroPlanner.Build(new[]
    {
        R(1, "echo A", keyword: "START"),
        R(2, "echo B", keyword: "goto AAA"),
        R(3, "echo C", keyword: "_START_"),
        R(4, "echo D", keyword: "LOOP"),
        R(5, "echo E", keyword: "GOTO_LOOP_"),
    });
    Assert(!invalid.IsValid && invalid.Errors.Count == 5, "5 个非法关键字各报一个错误：" + JoinErrors(invalid));
    AssertSequenceEqual(new[] { 1, 2, 3, 4, 5 }, invalid.Errors.Select(e => e.RowNumber ?? -1), "错误按行号排序");
    Assert(invalid.Errors.All(e => e.Field == MacroField.Keyword), "错误均定位跳转关键字列");
    Assert(invalid.Errors.All(e => e.Message.Contains("无效的跳转关键字") && e.Message.Contains("只允许 RANDOM、_LOOP、GOTO_LOOP")), "报错说明白名单：" + JoinErrors(invalid));
    Assert(invalid.Errors[1].Message.Contains("goto AAA"), "指出非法关键字原文：" + invalid.Errors[1].Message);

    // 命令行里的 goto 不再有特殊含义，按普通 cmd 命令原样执行（关键字列才做白名单校验）。
    var asCommand = MacroPlanner.Build(new[]
    {
        R(1, "goto AAA", "10", "20"),
        R(2, "echo ok", "30", "40"),
    });
    Assert(asCommand.IsValid && asCommand.Plan is not null, "命令列中的 goto 文本不再被当作跳转指令：" + JoinErrors(asCommand));
    AssertSequenceEqual(new[] { "goto AAA", "echo ok" }, asCommand.Plan!.Steps.Select(s => s.Command), "goto 仅作为普通命令文本");
    Assert(!asCommand.Plan.IsLooping, "不带 _LOOP / GOTO_LOOP 关键字时不是循环计划");

    // 关键字 trim + 不区分大小写。
    var mixed = MacroPlanner.Build(new[]
    {
        R(1, "echo A", "1", "1", " random "),
        R(2, "echo B", "2", "2", " _loop "),
        R(3, "echo C", "3", "3", " goto_loop "),
    });
    Assert(mixed.IsValid && mixed.Plan is not null, "关键字 trim 与大小写不敏感：" + JoinErrors(mixed));
    Assert(mixed.Plan!.IsLooping, "小写 _loop / goto_loop 也构成循环");
    AssertSequenceEqual(new[] { "echo A", "echo B", "echo C" }, mixed.Plan.Steps.Select(s => s.Command), "RANDOM / _LOOP / GOTO_LOOP 大小写不敏感");
    AssertSequenceEqual(new[] { 1, 0, 0 }, mixed.Plan.Steps.Select(s => s.RandomGroupId), "random 大小写不敏感仍属随机组");
    AssertSequenceEqual(new[] { 1, 2, 1 }, mixed.Plan.Steps.Select(s => s.NextStepIndex), "GOTO_LOOP 行回到 _LOOP 行");
});

Add("04 _LOOP 标记循环起始、GOTO_LOOP 行执行完命令并等待后跳回：_LOOP 之前的行只执行一次", async () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "echo FIRST", "10", "20"),
        R(2, "echo LOOP", "30", "40", "_LOOP"),
        R(3, "echo MID", "50", "60"),
        R(4, "echo BACK", "70", "70", "GOTO_LOOP"),
        R(5, "echo AFTER", "bad", "bad"),
    });
    Assert(result.IsValid && result.Plan is not null, "循环计划应有效：" + JoinErrors(result));
    var plan = result.Plan!;
    Assert(plan.IsLooping, "应标记为循环计划");
    AssertSequenceEqual(new[] { 1, 2, 3, 4 }, plan.Steps.Select(s => s.RowNumber), "可达步骤为第 1–4 行，GOTO_LOOP 之后的第 5 行不执行");
    AssertSequenceEqual(new[] { 1, 2, 3, 1 }, plan.Steps.Select(s => s.NextStepIndex), "第 1 行只执行一次；第 4 行执行并等待后回到第 2 行（步骤下标 1）");
    Assert(plan.Steps.All(s => !s.IsLast), "循环计划没有最后一步");
    AssertSequenceEqual(new[] { 10, 30, 50, 70 }, plan.Steps.Select(s => s.MinMs), "Min");
    AssertSequenceEqual(new[] { 20, 40, 60, 70 }, plan.Steps.Select(s => s.MaxMs), "Max");
    AssertSequenceEqual(new[] { 5 }, plan.UnexecutedRowNumbers, "GOTO_LOOP 之后不可达的第 5 行计入未执行行（且不校验其等待）");

    using var cts = new CancellationTokenSource();
    var log = new List<string>();
    var executingRows = new List<int>();
    int executions = 0;
    await AssertThrowsAsync<OperationCanceledException>(() => MacroRunner.RunAsync(
        plan,
        (command, _) =>
        {
            executions++;
            log.Add("exec:" + command);
            if (executions == 7)
            {
                cts.Cancel();
            }

            return Task.CompletedTask;
        },
        (ms, _) => { log.Add("wait:" + ms); return Task.CompletedTask; },
        p =>
        {
            if (p.Phase == MacroPhase.Executing)
            {
                executingRows.Add(p.Step.RowNumber);
            }
        },
        cts.Token,
        new Random(1)), "循环运行直到停止");

    AssertSequenceEqual(new[] { 1, 2, 3, 4, 2, 3, 4 }, executingRows, "第 1 行只执行一次，随后第 2→3→4 行循环；第 4 行命令每次执行");
    int firstBackIndex = log.IndexOf("exec:echo BACK");
    int backWaitIndex = log.IndexOf("wait:70", firstBackIndex);
    int secondLoopIndex = log.IndexOf("exec:echo LOOP", firstBackIndex + 1);
    Assert(backWaitIndex > firstBackIndex && secondLoopIndex > backWaitIndex, "GOTO_LOOP 行命令执行后先完成等待，再回到 _LOOP 行");
    AssertEqual(1, log.Count(x => x == "wait:70"), "第一次 BACK 执行后完成等待；第二次 BACK 在命令执行期间即被取消，不再进入等待");
});

AddSync("05 命令留空的 _LOOP / GOTO_LOOP 行是纯标记行：跳过、不校验等待，循环从下一条可执行命令开始/回到它", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "echo A", "10", "20"),
        R(2, "", "bad", "bad", "_LOOP"),
        R(3, "", "bad", "bad"),
        R(4, "echo X", "50", "60"),
        R(5, "echo Y", "70", "80"),
        R(6, "", "bad", "bad", "GOTO_LOOP"),
        R(7, "echo AFTER", "bad", "bad"),
    });
    Assert(result.IsValid && result.Plan is not null, "纯标记行不校验等待：" + JoinErrors(result));
    var plan = result.Plan!;
    Assert(plan.IsLooping, "应为循环计划");
    AssertSequenceEqual(new[] { 1, 4, 5 }, plan.Steps.Select(s => s.RowNumber), "只执行有命令的行");
    AssertSequenceEqual(new[] { 1, 2, 1 }, plan.Steps.Select(s => s.NextStepIndex), "第 1 行→第 4 行；第 5 行后经 GOTO_LOOP 标记行回到第 4 行");
    AssertSequenceEqual(new[] { 2, 3, 6, 7 }, plan.UnexecutedRowNumbers, "两行标记、空白占位与不可达行均未执行");
    AssertSequenceEqual(new[] { 50, 70 }, new[] { plan.Steps[1].MinMs, plan.Steps[2].MinMs }, "可执行步骤等待照常");
});

AddSync("06 循环边界行带命令：_LOOP 行每次先执行自身命令；GOTO_LOOP 行自身命令最后执行并等待后再回跳", () =>
{
    var onlyStartCommand = MacroPlanner.Build(new[]
    {
        R(1, "echo L", "10", "10", "_LOOP"),
        R(2, "echo B"),
        R(3, "", "", "", "GOTO_LOOP"),
        R(4, "echo AFTER"),
    }).Plan!;
    Assert(onlyStartCommand.IsLooping, "_LOOP 行带命令、GOTO_LOOP 纯标记也是循环");
    AssertSequenceEqual(new[] { 1, 2 }, onlyStartCommand.Steps.Select(s => s.RowNumber), "只执行 _LOOP 行与中间命令");
    AssertSequenceEqual(new[] { 1, 0 }, onlyStartCommand.Steps.Select(s => s.NextStepIndex), "中间命令执行后经 GOTO_LOOP 标记行回到 _LOOP 行自身");
    AssertSequenceEqual(new[] { 3, 4 }, onlyStartCommand.UnexecutedRowNumbers, "纯标记行与 GOTO_LOOP 之后的行未执行");

    var onlyEndCommand = MacroPlanner.Build(new[]
    {
        R(1, "echo A"),
        R(2, "", "", "", "_LOOP"),
        R(3, "echo X", "10", "10"),
        R(4, "echo BACK", "20", "20", "GOTO_LOOP"),
    }).Plan!;
    Assert(onlyEndCommand.IsLooping, "_LOOP 纯标记、GOTO_LOOP 行带命令也是循环");
    AssertSequenceEqual(new[] { 1, 3, 4 }, onlyEndCommand.Steps.Select(s => s.RowNumber), "第 1 行、循环内命令与 GOTO_LOOP 行命令");
    AssertSequenceEqual(new[] { 1, 2, 1 }, onlyEndCommand.Steps.Select(s => s.NextStepIndex), "GOTO_LOOP 行命令执行并等待后回到 _LOOP 之后的第一条命令（第 3 行）");
    AssertSequenceEqual(new[] { 2 }, onlyEndCommand.UnexecutedRowNumbers, "纯 _LOOP 标记行未执行");
});

AddSync("07 结构错误：_LOOP / GOTO_LOOP 缺对报错，定位跳转关键字列", () =>
{
    var onlyStart = MacroPlanner.Build(new[]
    {
        R(1, "echo A"),
        R(2, "echo L", "bad", "bad", "_LOOP"),
    });
    Assert(!onlyStart.IsValid && onlyStart.Errors.Count == 1, "只有 _LOOP 应报 1 个错误（等待不校验）：" + JoinErrors(onlyStart));
    Assert(onlyStart.Errors[0].RowNumber == 2 && onlyStart.Errors[0].Field == MacroField.Keyword, "定位第 2 行跳转关键字列");
    Assert(onlyStart.Errors[0].Message.Contains("_LOOP") && onlyStart.Errors[0].Message.Contains("缺少配对的") && onlyStart.Errors[0].Message.Contains("GOTO_LOOP"), "缺少 GOTO_LOOP 提示：" + onlyStart.Errors[0].Message);

    var onlyEnd = MacroPlanner.Build(new[]
    {
        R(1, "echo A"),
        R(2, "echo E", "bad", "bad", "GOTO_LOOP"),
    });
    Assert(!onlyEnd.IsValid && onlyEnd.Errors.Count == 1, "只有 GOTO_LOOP 应报 1 个错误（等待不校验）：" + JoinErrors(onlyEnd));
    Assert(onlyEnd.Errors[0].RowNumber == 2 && onlyEnd.Errors[0].Field == MacroField.Keyword, "定位第 2 行跳转关键字列");
    Assert(onlyEnd.Errors[0].Message.Contains("GOTO_LOOP") && onlyEnd.Errors[0].Message.Contains("缺少配对的") && onlyEnd.Errors[0].Message.Contains("_LOOP"), "缺少 _LOOP 提示：" + onlyEnd.Errors[0].Message);
});

AddSync("08 结构错误：_LOOP / GOTO_LOOP 各只能出现一次（不区分大小写），重复时指出首次出现行", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "echo A", "bad", "bad", "_LOOP"),
        R(2, "echo B", "bad", "bad", "goto_loop"),
        R(3, "echo C", "bad", "bad", " _loop "),
        R(4, "echo D", "bad", "bad", "GOTO_LOOP"),
    });
    Assert(!result.IsValid && result.Errors.Count == 2, "两个重复关键字各报一个错误：" + JoinErrors(result));
    AssertSequenceEqual(new[] { 3, 4 }, result.Errors.Select(e => e.RowNumber ?? -1), "错误按行号排序，仅报后续重复行");
    Assert(result.Errors.All(e => e.Field == MacroField.Keyword), "定位跳转关键字列");
    Assert(result.Errors[0].Message.Contains("_LOOP") && result.Errors[0].Message.Contains("第 1 行已使用"), "指出 _LOOP 首次出现行：" + result.Errors[0].Message);
    Assert(result.Errors[1].Message.Contains("GOTO_LOOP") && result.Errors[1].Message.Contains("第 2 行已使用"), "指出 GOTO_LOOP 首次出现行：" + result.Errors[1].Message);
});

AddSync("09 结构错误：_LOOP 必须位于 GOTO_LOOP 之前；结构错误先于等待错误并按行号排序", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "echo A", "bad", "1"),
        R(2, "echo BACK", "bad", "bad", "GOTO_LOOP"),
        R(3, "echo MID", "bad", "bad"),
        R(4, "echo START", "bad", "bad", "_LOOP"),
    });
    Assert(!result.IsValid && result.Errors.Count == 1, "逆序只报 1 个结构错误（等待不校验）：" + JoinErrors(result));
    Assert(result.Errors[0].RowNumber == 4 && result.Errors[0].Field == MacroField.Keyword, "定位第 4 行 _LOOP 的跳转关键字列");
    Assert(result.Errors[0].Message.Contains("必须位于") && result.Errors[0].Message.Contains("GOTO_LOOP") && result.Errors[0].Message.Contains("第 2 行"), "指出 GOTO_LOOP 所在行：" + result.Errors[0].Message);

    var mixed = MacroPlanner.Build(new[]
    {
        R(1, "echo A", "bad", "1", "BAD"),
        R(2, "echo B", "-2", "1", "GOTO_LOOP"),
        R(3, "echo C", "bad", "bad", "_LOOP"),
        R(4, "echo D", "bad", "bad", "OTHER"),
    });
    Assert(!mixed.IsValid && mixed.Errors.Count == 3, "非法关键字与逆序合并报错：" + JoinErrors(mixed));
    AssertSequenceEqual(new[] { 1, 3, 4 }, mixed.Errors.Select(e => e.RowNumber ?? -1), "按行号排序");
    Assert(mixed.Errors.All(e => e.Field == MacroField.Keyword), "均定位跳转关键字列");
});

AddSync("10 RANDOM 组结构：连续 RANDOM 行成一组（大小写不敏感），非连续行分成不同组", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "echo A", "10", "20", "RANDOM"),
        R(2, "echo B", "30", "40", " random "),
        R(3, "", "", ""),
        R(4, "echo C", keyword: "RANDOM"),
        R(5, "echo D", keyword: "Random"),
        R(6, "echo E"),
        R(7, "echo F"),
    });

    Assert(result.IsValid && result.Plan is not null, "RANDOM 组应有效：" + JoinErrors(result));
    var plan = result.Plan!;
    Assert(plan.HasRandomGroups, "应识别出随机组");
    AssertSequenceEqual(new[] { 1, 2, 4, 5, 6, 7 }, plan.Steps.Select(s => s.RowNumber), "步骤按表格顺序连续排列");
    AssertSequenceEqual(new[] { 1, 1, 2, 2, 0, 0 }, plan.Steps.Select(s => s.RandomGroupId), "连续 RANDOM 行共享组号，非连续为不同组");
    AssertSequenceEqual(new[] { 2, 2, 4, 4, 5, -1 }, plan.Steps.Select(s => s.NextStepIndex), "整个随机组执行完后才进入下一块");
    Assert(!plan.Steps[0].IsLast && !plan.Steps[1].IsLast && plan.Steps[5].IsLast, "只有最后一步 IsLast");
    AssertSequenceEqual(new[] { 3 }, plan.UnexecutedRowNumbers, "空白占位行未执行");
    Assert(!plan.IsLooping, "非循环计划");

    var single = MacroPlanner.Build(new[] { R(1, "echo only", keyword: "random") });
    Assert(single.IsValid && single.Plan!.Steps.Single().RandomGroupId == 1, "单行 RANDOM 也是随机组（组内仅一条）");
});

AddSync("11 RANDOM 校验：命令不能为空、等待照常校验；goto 不再特殊（普通命令）", () =>
{
    var blank = MacroPlanner.Build(new[]
    {
        R(1, "", "bad", "bad", "RANDOM"),
        R(2, "echo ok"),
    });
    Assert(!blank.IsValid && blank.Errors.Count == 1, "RANDOM 行命令空白应报 1 个错误：" + JoinErrors(blank));
    Assert(blank.Errors[0].RowNumber == 1 && blank.Errors[0].Field == MacroField.Command, "定位命令列");
    Assert(blank.Errors[0].Message.Contains("RANDOM") && blank.Errors[0].Message.Contains("不能为空"), "提示：" + blank.Errors[0].Message);

    var gotoCommand = MacroPlanner.Build(new[]
    {
        R(1, "goto x", keyword: "RANDOM"),
        R(2, "echo x"),
    });
    Assert(gotoCommand.IsValid && gotoCommand.Plan is not null, "RANDOM 行中的 goto 文本按普通命令执行：" + JoinErrors(gotoCommand));
    AssertSequenceEqual(new[] { "goto x", "echo x" }, gotoCommand.Plan!.Steps.Select(s => s.Command), "命令原样保留");
    Assert(gotoCommand.Plan.Steps[0].RandomGroupId == 1, "第 1 行仍属随机组");

    var badWait = MacroPlanner.Build(new[]
    {
        R(1, "echo A", "x", "", "RANDOM"),
        R(2, "echo B", "100", "50", "RANDOM"),
        R(3, "echo C", "-1", "0", "RANDOM"),
    });
    Assert(!badWait.IsValid && badWait.Errors.Count == 3, "RANDOM 组等待错误应有 3 个：" + JoinErrors(badWait));
    AssertSequenceEqual(new[] { 1, 2, 3 }, badWait.Errors.Select(e => e.RowNumber ?? -1), "错误行号顺序");
    AssertSequenceEqual(new[] { MacroField.Min, MacroField.Max, MacroField.Min }, badWait.Errors.Select(e => e.Field), "错误所在列");
    Assert(badWait.Errors[0].Message.Contains("abc") || badWait.Errors[0].Message.Contains("“x”"), "第 1 行报最小等待整数：" + badWait.Errors[0].Message);
});

AddSync("12 循环与 RANDOM 组合：_LOOP 之前的行只执行一次，循环内随机组每次回到仍同组；GOTO_LOOP 之后不可达", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "echo A", "1", "1", "RANDOM"),
        R(2, "echo B", "2", "2", "RANDOM"),
        R(3, "", "", ""),
        R(4, "echo L", "3", "3", "_LOOP"),
        R(5, "echo R1", "4", "4", "RANDOM"),
        R(6, "echo R2", "5", "5", "RANDOM"),
        R(7, "echo BACK", "6", "6", "GOTO_LOOP"),
        R(8, "", "bad", "bad"),
    });
    Assert(result.IsValid && result.Plan is not null, "组合计划应有效：" + JoinErrors(result));
    var plan = result.Plan!;
    Assert(plan.IsLooping && plan.HasRandomGroups, "同时含循环与随机组");
    AssertSequenceEqual(new[] { 1, 2, 4, 5, 6, 7 }, plan.Steps.Select(s => s.RowNumber), "可达步骤");
    AssertSequenceEqual(new[] { 1, 1, 0, 2, 2, 0 }, plan.Steps.Select(s => s.RandomGroupId), "两个随机组分别编号");
    AssertSequenceEqual(new[] { 2, 2, 3, 5, 5, 2 }, plan.Steps.Select(s => s.NextStepIndex), "循环前随机组进入 _LOOP 行；循环内随机组结束后进入 GOTO_LOOP 行，GOTO_LOOP 行回到 _LOOP 行（步骤下标 2）");
    AssertSequenceEqual(new[] { 3, 8 }, plan.UnexecutedRowNumbers, "占位行与不可达行未执行");
});

AddSync("13 循环体内没有可执行命令时报错（全局错误，定位跳转关键字）", () =>
{
    var markerOnly = MacroPlanner.Build(new[]
    {
        R(1, "echo BEFORE", "10", "20"),
        R(2, "", "bad", "bad", "_LOOP"),
        R(3, "", "bad", "bad"),
        R(4, "   ", "bad", "bad", "GOTO_LOOP"),
    });
    Assert(!markerOnly.IsValid && markerOnly.Errors.Count == 1, "空循环应报 1 个错误：" + JoinErrors(markerOnly));
    Assert(markerOnly.Errors[0].RowNumber is null && markerOnly.Errors[0].Field == MacroField.Keyword, "全局错误定位跳转关键字");
    Assert(markerOnly.Errors[0].Message.Contains("内没有任何可执行命令") && markerOnly.Errors[0].Message.Contains("第 2 行") && markerOnly.Errors[0].Message.Contains("第 4 行"), "提示循环范围：" + markerOnly.Errors[0].Message);

    var withAfter = MacroPlanner.Build(new[]
    {
        R(1, "", "", "", "_LOOP"),
        R(2, "", "", "", "GOTO_LOOP"),
        R(3, "echo AFTER", "10", "20"),
    });
    Assert(!withAfter.IsValid && withAfter.Errors.Count == 1, "循环体全空、仅 GOTO_LOOP 之后有命令仍报空循环：" + JoinErrors(withAfter));
    Assert(withAfter.Errors[0].RowNumber is null && withAfter.Errors[0].Message.Contains("第 1 行") && withAfter.Errors[0].Message.Contains("第 2 行"), "提示：" + withAfter.Errors[0].Message);

    var beforeOnly = MacroPlanner.Build(new[]
    {
        R(1, "echo BEFORE"),
        R(2, "", "", "", "_LOOP"),
        R(3, "", "", "", "GOTO_LOOP"),
    });
    Assert(!beforeOnly.IsValid && beforeOnly.Errors.Single().Message.Contains("内没有任何可执行命令"), "循环前有命令也不能弥补空循环：" + JoinErrors(beforeOnly));
});

AddSync("14 没有可执行步骤 / 空表：全局报错，不校验占位行", () =>
{
    var empty = MacroPlanner.Build(Array.Empty<MacroRowData>());
    Assert(!empty.IsValid && empty.Errors.Count == 1, "空表应报错");
    AssertEqual("宏步骤：至少需要一条命令，请先添加命令行", empty.Errors[0].Display, "空表提示");

    var placeholders = MacroPlanner.Build(new[]
    {
        R(1, "", "bad", "bad"),
        R(2, ""),
        R(3, "   "),
    });
    Assert(!placeholders.IsValid && placeholders.Errors.Count == 1, "只有占位行应报错：" + JoinErrors(placeholders));
    Assert(placeholders.Errors[0].RowNumber is null && placeholders.Errors[0].Field == MacroField.MacroSteps, "定位全局步骤");
    AssertEqual("宏步骤：没有可执行的步骤：请至少填写一条非空命令", placeholders.Errors[0].Display, "没有可执行步骤提示");
});

AddSync("15 等待时间校验：整数 / 非负 / 最大不小于最小；空白默认 1000；被跳过行不校验", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "echo A", "abc", "10"),
        R(2, "echo B", "-1", "10"),
        R(3, "echo C", "500", "100"),
        R(4, "echo D", "10", "xyz"),
        R(5, "echo E", " 20 ", " 20 "),
    });
    Assert(!result.IsValid && result.Errors.Count == 4, "应有 4 个等待错误：" + JoinErrors(result));
    AssertSequenceEqual(new[] { 1, 2, 3, 4 }, result.Errors.Select(e => e.RowNumber ?? -1), "错误按行号排序");
    AssertSequenceEqual(new[] { MacroField.Min, MacroField.Min, MacroField.Max, MacroField.Max }, result.Errors.Select(e => e.Field), "错误所在列");
    Assert(result.Errors[0].Message.Contains("最小等待时间必须是整数") && result.Errors[0].Message.Contains("abc"), "第 1 行提示：" + result.Errors[0].Message);
    Assert(result.Errors[1].Message.Contains("最小等待时间不能小于 0") && result.Errors[1].Message.Contains("-1"), "第 2 行提示：" + result.Errors[1].Message);
    Assert(result.Errors[2].Message.Contains("最大等待（100）不能小于最小等待（500）"), "第 3 行提示：" + result.Errors[2].Message);
    Assert(result.Errors[3].Message.Contains("最大等待时间必须是整数") && result.Errors[3].Message.Contains("xyz"), "第 4 行提示：" + result.Errors[3].Message);

    var defaultMax = MacroPlanner.Build(new[] { R(1, "echo A", "1500", "") });
    Assert(!defaultMax.IsValid && defaultMax.Errors.Count == 1, "空白最大等待按 1000 比较：" + JoinErrors(defaultMax));
    AssertEqual("最大等待（1000）不能小于最小等待（1500）", defaultMax.Errors[0].Message, "默认值比较提示");

    var loopSkipped = MacroPlanner.Build(new[]
    {
        R(1, "echo GOOD", "", "", " _LOOP "),
        R(2, "  echo NEXT  ", "", ""),
        R(3, "", "bad", "bad", "GOTO_LOOP"),
        R(4, "echo BAD", "bad", "bad"),
    });
    Assert(loopSkipped.IsValid && loopSkipped.Plan is not null, "命令留空的 GOTO_LOOP 标记行与之后不可达行不校验等待：" + JoinErrors(loopSkipped));
    var loopPlan = loopSkipped.Plan!;
    AssertSequenceEqual(new[] { 1, 2 }, loopPlan.Steps.Select(s => s.RowNumber), "只执行第 1、2 行");
    AssertSequenceEqual(new[] { 1000, 1000 }, loopPlan.Steps.Select(s => s.MinMs), "空白最小等待默认 1000");
    AssertSequenceEqual(new[] { 1000, 1000 }, loopPlan.Steps.Select(s => s.MaxMs), "空白最大等待默认 1000");
    AssertSequenceEqual(new[] { 1, 0 }, loopPlan.Steps.Select(s => s.NextStepIndex), "第 2 行后经 GOTO_LOOP 标记行回到第 1 行");
    AssertSequenceEqual(new[] { 3, 4 }, loopPlan.UnexecutedRowNumbers, "标记行与不可达行未执行");
});

AddSync("16 结构错误按行号排序并先于等待错误返回；GOTO_LOOP 之后的行仍校验结构但不校验等待", () =>
{
    var structural = MacroPlanner.Build(new[]
    {
        R(1, "echo A", "bad", "1", "AAA"),
        R(2, "echo B", "-2", "1", "_LOOP"),
        R(3, "echo C", "bad", "bad", "GOTO_LOOP"),
        R(4, "echo D", "5", "2", "GOTO_LOOP"),
    });
    Assert(!structural.IsValid && structural.Errors.Count == 2, "结构错误阶段只报非法关键字与重复 GOTO_LOOP：" + JoinErrors(structural));
    AssertSequenceEqual(new[] { 1, 4 }, structural.Errors.Select(e => e.RowNumber ?? -1), "错误按行号排序");
    AssertSequenceEqual(new[] { MacroField.Keyword, MacroField.Keyword }, structural.Errors.Select(e => e.Field), "错误所在列");
    Assert(structural.Errors[0].Message.Contains("无效的跳转关键字") && structural.Errors[1].Message.Contains("重复"), "错误内容：" + JoinErrors(structural));

    var afterEnd = MacroPlanner.Build(new[]
    {
        R(1, "echo A", "1", "1", "_LOOP"),
        R(2, "echo B", "1", "1", "GOTO_LOOP"),
        R(3, "echo C", "bad", "bad", "BAD"),
        R(4, "", "", "", "_LOOP"),
    });
    Assert(!afterEnd.IsValid && afterEnd.Errors.Count == 2, "不可达行的非法关键字与重复 _LOOP 仍校验：" + JoinErrors(afterEnd));
    AssertSequenceEqual(new[] { 3, 4 }, afterEnd.Errors.Select(e => e.RowNumber ?? -1), "按行号排序");
    Assert(afterEnd.Errors[0].Message.Contains("无效的跳转关键字") && afterEnd.Errors[1].Message.Contains("_LOOP") && afterEnd.Errors[1].Message.Contains("第 1 行已使用"), "错误内容：" + JoinErrors(afterEnd));
});

AddSync("17 宏脚本导出/解析（4 列）：表头、特殊字符、空白与空字段往返一致", () =>
{
    var rows = new[]
    {
        R(1, "echo 你好, \"世界\"", "100", "200", "_loop"),
        R(2, "  echo 前后空白  ", "0", "0"),
        R(3, "echo C", "", "", "RANDOM"),
        R(4, "", "10", "20", "GOTO_LOOP"),
    };

    string text = MacroScriptFile.Serialize(rows);
    string[] lines = text.Split("\r\n");
    AssertEqual(6, lines.Length, "序列化行数（表头 + 4 行 + 末尾空串）");
    AssertEqual("命令字符串,最小等待(ms),最大等待(ms),跳转关键字", lines[0], "首行表头（4 列）");
    AssertEqual(MacroScriptFile.ChineseHeader, lines[0], "中文表头常量");
    AssertEqual("\"echo 你好, \"\"世界\"\"\",100,200,_loop", lines[1], "逗号和双引号字段按 CSV 规则加引号转义");
    AssertEqual("\"  echo 前后空白  \",0,0,", lines[2], "首尾空白字段加引号保留");
    AssertEqual("echo C,,,RANDOM", lines[3], "空白等待字段以连续逗号表示");
    AssertEqual(",10,20,GOTO_LOOP", lines[4], "命令空白、关键字保留");
    Assert(text.EndsWith("\r\n", StringComparison.Ordinal), "行尾使用 CRLF");

    var parsed = MacroScriptFile.Parse(text);
    Assert(parsed.IsSuccess && parsed.Errors.Count == 0, "解析应成功：" + string.Join(" | ", parsed.Errors));
    AssertEqual(4, parsed.Rows.Count, "解析行数");
    AssertSequenceEqual(new[] { "echo 你好, \"世界\"", "  echo 前后空白  ", "echo C", "" }, parsed.Rows.Select(r => r.Command), "命令原文");
    AssertSequenceEqual(new[] { "100", "0", "", "10" }, parsed.Rows.Select(r => r.Min), "最小等待");
    AssertSequenceEqual(new[] { "200", "0", "", "20" }, parsed.Rows.Select(r => r.Max), "最大等待");
    AssertSequenceEqual(new[] { "_loop", "", "RANDOM", "GOTO_LOOP" }, parsed.Rows.Select(r => r.Keyword), "跳转关键字");
    AssertSequenceEqual(new[] { 1, 2, 3, 4 }, parsed.Rows.Select(r => r.RowNumber), "行号重新从 1 开始");

    string relaxed = "\uFEFF\r\n  命令字符串 , 最小等待（ms）, 最大等待 (ms) , 跳转关键字 \r\n\r\n  echo a ,100,100, _LOOP \r\n\r\n";
    var parsedRelaxed = MacroScriptFile.Parse(relaxed);
    Assert(parsedRelaxed.IsSuccess, "宽松表头/空行/全角括号应可解析：" + string.Join(" | ", parsedRelaxed.Errors));
    AssertEqual(1, parsedRelaxed.Rows.Count, "宽松解析行数");
    AssertEqual("echo a", parsedRelaxed.Rows[0].Command, "普通字段去首尾空格");
    AssertEqual("_LOOP", parsedRelaxed.Rows[0].Keyword, "关键字字段去首尾空格");

    var legacyHeader = "命令字符串,命令执行后的最小等待(ms),命令执行后的最大等待(ms),跳转关键字\r\necho ok,100,100,\r\n";
    Assert(MacroScriptFile.Parse(legacyHeader).IsSuccess, "带“命令执行后的”前缀的旧版 4 列中文表头仍兼容");
});

AddSync("18 宏脚本解析错误：空文件、表头错误、旧 5 列格式、列数错误、引号错误逐行报错", () =>
{
    var empty = MacroScriptFile.Parse("");
    Assert(!empty.IsSuccess && empty.Errors.Single().Contains("文件内容为空"), "空文件提示");

    var headerOnly = MacroScriptFile.Parse(MacroScriptFile.Header + "\r\n");
    Assert(!headerOnly.IsSuccess && headerOnly.Errors.Single().Contains("没有宏步骤"), "只有表头提示");

    var badHeader = MacroScriptFile.Parse("id,command\r\necho a,100,100,\r\n");
    Assert(!badHeader.IsSuccess && badHeader.Errors.Single().Contains("第 1 行") && badHeader.Errors.Single().Contains("表头"), "表头错误提示");

    var oldHeader = MacroScriptFile.Parse("编号,命令字符串,命令执行后的最小等待(ms),命令执行后的最大等待(ms),下一个编号\r\n1,echo a,100,100,2\r\n");
    Assert(!oldHeader.IsSuccess && oldHeader.Errors.Single().Contains("缺少或无法识别表头") && oldHeader.Errors.Single().Contains(MacroScriptFile.ChineseHeader), "旧 5 列格式不再被接受：" + string.Join(" | ", oldHeader.Errors));

    var badColumns = MacroScriptFile.Parse(MacroScriptFile.Header + "\r\necho a,100,100\r\necho b,100,100,start,extra\r\n");
    Assert(!badColumns.IsSuccess && badColumns.Errors.Count == 2, "两行列数错误");
    Assert(badColumns.Errors[0].Contains("第 2 行") && badColumns.Errors[0].Contains("应为 4 列，实际为 3 列"), "第 2 行少列：" + badColumns.Errors[0]);
    Assert(badColumns.Errors[1].Contains("第 3 行") && badColumns.Errors[1].Contains("应为 4 列，实际为 5 列"), "第 3 行多列：" + badColumns.Errors[1]);

    var badQuotes = MacroScriptFile.Parse(
        MacroScriptFile.Header + "\r\n" +
        "\"echo 未闭合,100,100,\r\n" +
        "\"echo\"多余,100,100,\r\n" +
        "ec\"ho,100,100,\r\n" +
        "echo ok,100,100,\r\n");
    Assert(!badQuotes.IsSuccess, "引号错误应失败");
    AssertEqual(3, badQuotes.Errors.Count, "引号错误数量");
    Assert(badQuotes.Errors[0].Contains("第 2 行") && badQuotes.Errors[0].Contains("双引号未闭合"), "未闭合引号");
    Assert(badQuotes.Errors[1].Contains("第 3 行") && badQuotes.Errors[1].Contains("多余字符"), "引号后多余字符");
    Assert(badQuotes.Errors[2].Contains("第 4 行") && badQuotes.Errors[2].Contains("未用双引号包裹"), "未包裹字段内引号");
});

AddSync("19 宏脚本文件读写：UTF-8 BOM、UTF-16 与导入后直接参与执行规划（含 _LOOP / GOTO_LOOP 与 RANDOM）", () =>
{
    string dir = Path.Combine(Path.GetTempPath(), "cmd_for_test_script_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        string exportPath = Path.Combine(dir, "宏脚本.txt");
        var rows = new[]
        {
            R(1, "echo ONCE", "", ""),
            R(2, "", "", "", "_LOOP"),
            R(3, "echo 你好, \"世界\"", "", "", "RANDOM"),
            R(4, "set ORDER=AB", "", "", "random"),
            R(5, "echo %ORDER%", "50", ""),
            R(6, "", "", "", "GOTO_LOOP"),
            R(7, "echo AFTER", "bad", "bad"),
        };
        MacroScriptFile.Write(exportPath, rows);

        byte[] bytes = File.ReadAllBytes(exportPath);
        Assert(bytes.Length > 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, "导出文件应带 UTF-8 BOM（记事本可正确识别中文）");
        string fileText = File.ReadAllText(exportPath, Encoding.UTF8);
        Assert(fileText.Contains("echo 你好, \"\"世界\"\"", StringComparison.Ordinal), "导出文件包含转义后的中文与引号");
        Assert(fileText.Contains(",RANDOM\r\n", StringComparison.Ordinal), "导出文件包含跳转关键字");
        Assert(fileText.Contains(",_LOOP\r\n", StringComparison.Ordinal) && fileText.Contains(",GOTO_LOOP\r\n", StringComparison.Ordinal), "导出文件原样保留 _LOOP / GOTO_LOOP");

        string readBack = MacroScriptFile.Read(exportPath);
        var parsed = MacroScriptFile.Parse(readBack);
        Assert(parsed.IsSuccess, "文件读回并解析成功：" + string.Join(" | ", parsed.Errors));
        AssertEqual(7, parsed.Rows.Count, "导入行数");
        AssertSequenceEqual(new[] { "", "_LOOP", "RANDOM", "random", "", "GOTO_LOOP", "" }, parsed.Rows.Select(r => r.Keyword), "导入关键字原样保留");

        var planResult = MacroPlanner.Build(parsed.Rows);
        Assert(planResult.IsValid, "导入的步骤应可直接通过宏校验：" + JoinErrors(planResult));
        var plan = planResult.Plan!;
        Assert(plan.IsLooping, "_LOOP 第 2 行到 GOTO_LOOP 第 6 行形成循环");
        AssertSequenceEqual(new[] { 1, 3, 4, 5 }, plan.Steps.Select(s => s.RowNumber), "执行步骤行号（纯标记行与不可达行不产生步骤）");
        AssertSequenceEqual(new[] { 0, 1, 1, 0 }, plan.Steps.Select(s => s.RandomGroupId), "第 3、4 行同属随机组 1，第 1、5 行普通步骤");
        AssertSequenceEqual(new[] { 1, 3, 3, 1 }, plan.Steps.Select(s => s.NextStepIndex), "第 1 行进入循环；随机组后到第 5 行；第 5 行等待后回到随机组");
        AssertSequenceEqual(new[] { 1000, 1000, 1000, 50 }, plan.Steps.Select(s => s.MinMs), "最小等待（空白默认 1000）");
        AssertSequenceEqual(new[] { 1000, 1000, 1000, 1000 }, plan.Steps.Select(s => s.MaxMs), "最大等待（空白默认 1000）");
        AssertEqual("echo 你好, \"世界\"", plan.Steps[1].Command, "导入命令原文保留");
        AssertSequenceEqual(new[] { 2, 6, 7 }, plan.UnexecutedRowNumbers, "纯 _LOOP 标记行、纯 GOTO_LOOP 标记行与 GOTO_LOOP 之后的第 7 行未执行");

        string utf16Path = Path.Combine(dir, "utf16.txt");
        string scriptText = MacroScriptFile.Header + "\r\necho 中文,0,0,\r\n";
        File.WriteAllText(utf16Path, scriptText, Encoding.Unicode);
        var parsedUtf16 = MacroScriptFile.Parse(MacroScriptFile.Read(utf16Path));
        Assert(parsedUtf16.IsSuccess && parsedUtf16.Rows.Single().Command == "echo 中文", "UTF-16 LE BOM 文件应可读取");

        AssertThrows<FileNotFoundException>(() => MacroScriptFile.Read(Path.Combine(dir, "不存在.txt")), "读取不存在的文件");
    }
    finally
    {
        Directory.Delete(dir, recursive: true);
    }
});

AddSync("20 宏脚本导出：命令或跳转关键字包含换行符时拒绝导出", () =>
{
    var commandNewLine = new[]
    {
        R(1, "echo a\necho b", "100", "100"),
        R(2, "echo ok", "100", "100"),
    };
    AssertThrows<InvalidOperationException>(() => MacroScriptFile.Serialize(commandNewLine), "命令包含换行符");

    var keywordNewLine = new[] { R(1, "echo ok", "100", "100", "_LOOP\r\nGOTO_LOOP") };
    AssertThrows<InvalidOperationException>(() => MacroScriptFile.Serialize(keywordNewLine), "跳转关键字包含换行符");
});

// =====================================================================
// Runner 测试
// =====================================================================

Add("21 Runner 按顺序执行，每一步（含最后一步）后等待，进度完整", async () =>
{
    var plan = MacroPlanner.Build(new[]
    {
        R(1, "echo A", "100", "100"),
        R(2, "echo B", "200", "200"),
        R(3, "echo C", "0", "0"),
    }).Plan!;

    var log = new List<string>();
    var progress = new List<MacroProgress>();

    await MacroRunner.RunAsync(
        plan,
        (command, _) => { log.Add("exec:" + command); return Task.CompletedTask; },
        (ms, _) => { log.Add("wait:" + ms); return Task.CompletedTask; },
        progress.Add,
        default,
        new Random(7));

    AssertSequenceEqual(
        new[] { "exec:echo A", "wait:100", "exec:echo B", "wait:200", "exec:echo C", "wait:0" },
        log,
        "执行/等待顺序");

    AssertEqual(6, progress.Count, "进度回调次数");
    AssertSequenceEqual(
        new[] { MacroPhase.Executing, MacroPhase.Waiting, MacroPhase.Executing, MacroPhase.Waiting, MacroPhase.Executing, MacroPhase.Waiting },
        progress.Select(p => p.Phase),
        "进度阶段");
    AssertSequenceEqual(new[] { 100, 100, 200, 200, 0, 0 }, progress.Select(p => p.DelayMs), "进度等待时长（Waiting 沿用 Executing 的随机值）");
    AssertSequenceEqual(new[] { 1, 1, 2, 2, 3, 3 }, progress.Select(p => p.StepNumber), "本轮步骤序号");
    AssertSequenceEqual(new[] { 1, 1, 2, 2, 3, 3 }, progress.Select(p => p.Step.RowNumber), "进度对应行号");
    Assert(progress.All(p => p.TotalSteps == 3), "TotalSteps 为计划步骤总数");
});

AddSync("22 NextDelay 闭区间随机（包含 min 和 max 端点）与非法参数", () =>
{
    var rng = new Random(12345);
    var seen = new HashSet<int>();
    for (int i = 0; i < 300; i++)
    {
        int delay = MacroRunner.NextDelay(rng, 50, 60);
        Assert(delay >= 50 && delay <= 60, $"等待 {delay} 超出 [50,60]");
        seen.Add(delay);
    }

    Assert(seen.Contains(50) && seen.Contains(60), "应能随机到 min 和 max 两个端点");
    AssertEqual(7, MacroRunner.NextDelay(rng, 7, 7), "Min=Max 固定值");

    AssertThrows<ArgumentOutOfRangeException>(() => MacroRunner.NextDelay(rng, 10, 5), "max < min 应抛出异常");
    AssertThrows<ArgumentOutOfRangeException>(() => MacroRunner.NextDelay(rng, -1, 5), "min < 0 应抛出异常");
});

Add("23 Runner 在等待阶段被取消后不再执行下一步", async () =>
{
    var plan = MacroPlanner.Build(new[]
    {
        R(1, "echo A", "10", "10"),
        R(2, "echo B", "10", "10"),
        R(3, "echo C", "10", "10"),
    }).Plan!;

    using var cts = new CancellationTokenSource();
    int executed = 0;
    int progresses = 0;

    await AssertThrowsAsync<OperationCanceledException>(() => MacroRunner.RunAsync(
        plan,
        (_, _) => { executed++; return Task.CompletedTask; },
        (_, _) => { cts.Cancel(); return Task.CompletedTask; },
        _ => progresses++,
        cts.Token), "等待阶段取消执行");

    AssertEqual(1, executed, "取消后不应继续执行");
    AssertEqual(2, progresses, "仅产生第一步的 Executing/Waiting 进度");
});

Add("24 Runner _LOOP / GOTO_LOOP 循环反复执行直到取消：StepNumber 累计递增，TotalSteps 固定", async () =>
{
    var plan = MacroPlanner.Build(new[]
    {
        R(1, "echo Z", "0", "0", "_LOOP"),
        R(2, "echo P", "0", "0"),
        R(3, "", "", "", "GOTO_LOOP"),
    }).Plan!;
    Assert(plan.IsLooping && plan.Steps.Count == 2, "应为两步循环计划");

    using var cts = new CancellationTokenSource();
    var log = new List<string>();
    var progress = new List<MacroProgress>();
    int executions = 0;
    await AssertThrowsAsync<OperationCanceledException>(() => MacroRunner.RunAsync(
        plan,
        (command, _) =>
        {
            executions++;
            log.Add("exec:" + command);
            if (executions == 5)
            {
                cts.Cancel();
            }

            return Task.CompletedTask;
        },
        (ms, _) => { log.Add("wait:" + ms); return Task.CompletedTask; },
        progress.Add,
        cts.Token,
        new Random(5)), "循环执行取消");

    AssertSequenceEqual(
        new[] { "exec:echo Z", "wait:0", "exec:echo P", "wait:0", "exec:echo Z", "wait:0", "exec:echo P", "wait:0", "exec:echo Z" },
        log,
        "循环按 Z → P → Z → P → Z 反复执行");
    AssertSequenceEqual(new[] { 1, 1, 2, 2, 3, 3, 4, 4, 5 }, progress.Select(p => p.StepNumber), "StepNumber 累计递增");
    Assert(progress.All(p => p.TotalSteps == 2), "TotalSteps 始终为每轮步骤数 2");
    AssertSequenceEqual(new[] { 1, 2, 1, 2, 1 }, progress.Where(p => p.Phase == MacroPhase.Executing).Select(p => p.Step.RowNumber), "Executing 进度对应行号");
    Assert(progress[8].StepNumber == 5 && progress[8].Phase == MacroPhase.Executing && progress[8].Step.RowNumber == 1, "第五次执行前取消，只产生 Executing 进度");
});

Add("25 Runner 循环在等待阶段被取消后立即停止", async () =>
{
    var plan = MacroPlanner.Build(new[]
    {
        R(1, "echo A", "10", "10", "_LOOP"),
        R(2, "", "", "", "GOTO_LOOP"),
    }).Plan!;

    using var cts = new CancellationTokenSource();
    int executed = 0;

    await AssertThrowsAsync<OperationCanceledException>(() => MacroRunner.RunAsync(
        plan,
        (_, _) => { executed++; return Task.CompletedTask; },
        (_, _) => { cts.Cancel(); return Task.CompletedTask; },
        cancellationToken: cts.Token), "循环等待阶段取消执行");

    AssertEqual(1, executed, "取消后不应再进入下一轮");
});

Add("26 Pause 阻塞 Runner 步骤，Resume 后继续；暂停中取消立即结束", async () =>
{
    var plan = MacroPlanner.Build(new[]
    {
        R(1, "echo A", "0", "0"),
        R(2, "echo B", "0", "0"),
    }).Plan!;

    var pause = new MacroPauseController();
    var log = new List<string>();
    pause.Pause();
    Assert(pause.IsPaused, "Pause 后 IsPaused 应为 true");

    using var cts = new CancellationTokenSource();
    Task run = MacroRunner.RunAsync(
        plan,
        (command, _) => { log.Add("exec:" + command); return Task.CompletedTask; },
        (ms, ct) => pause.DelayAsync(ms, ct),
        cancellationToken: cts.Token,
        pause: pause);

    await Task.Delay(120);
    Assert(!run.IsCompleted && log.Count == 0, "暂停时不应开始执行任何命令");

    pause.Resume();
    Assert(!pause.IsPaused, "Resume 后 IsPaused 应为 false");
    await run.WaitAsync(TimeSpan.FromSeconds(3));
    AssertSequenceEqual(new[] { "exec:echo A", "exec:echo B" }, log, "Resume 后继续执行全部步骤");

    pause.Pause();
    using var cts2 = new CancellationTokenSource();
    Task run2 = MacroRunner.RunAsync(
        plan,
        (_, _) => { log.Add("should-not-execute"); return Task.CompletedTask; },
        (ms, ct) => pause.DelayAsync(ms, ct),
        cancellationToken: cts2.Token,
        pause: pause);

    await Task.Delay(80);
    Assert(!run2.IsCompleted, "暂停中 Runner 应保持等待");
    cts2.Cancel();
    await AssertThrowsAsync<OperationCanceledException>(() => run2, "暂停中取消应立即抛出取消异常");
    Assert(!log.Contains("should-not-execute"), "取消后不得再执行命令");
    pause.Resume();
});

Add("27 MacroPauseController.DelayAsync 暂停冻结剩余等待，继续后补足；暂停中取消立即结束", async () =>
{
    var pause = new MacroPauseController();
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var stopwatch = Stopwatch.StartNew();
    Task delay = pause.DelayAsync(300, cts.Token);

    await Task.Delay(70);
    pause.Pause();
    await Task.Delay(330);
    Assert(!delay.IsCompleted, "暂停期间等待不应完成（已超过原等待总时长 300 ms）");
    Assert(pause.IsPaused, "暂停状态应保持");

    pause.Resume();
    await delay.WaitAsync(TimeSpan.FromSeconds(2));
    stopwatch.Stop();
    Assert(stopwatch.ElapsedMilliseconds >= 500, $"继续后应补足剩余等待（实际 {stopwatch.ElapsedMilliseconds} ms，应约 600 ms）");

    pause.Pause();
    using var cts2 = new CancellationTokenSource();
    Task canceledDelay = pause.DelayAsync(500, cts2.Token);
    await Task.Delay(60);
    Assert(!canceledDelay.IsCompleted, "暂停中的等待应保持挂起");
    cts2.Cancel();
    await AssertThrowsAsync<OperationCanceledException>(() => canceledDelay, "暂停中的等待取消应抛出取消异常");
    pause.Resume();
});

Add("28 Runner 在命令执行前生成随机延时并随 Executing 进度返回（命令执行期间即可显示）", async () =>
{
    var plan = MacroPlanner.Build(new[]
    {
        R(1, "echo A", "800", "900"),
        R(2, "echo B", "50", "60"),
    }).Plan!;

    var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var firstProgress = new TaskCompletionSource<MacroProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
    var progress = new List<MacroProgress>();
    var delays = new List<int>();

    Task run = MacroRunner.RunAsync(
        plan,
        async (command, _) =>
        {
            if (command == "echo A")
            {
                await gate.Task;
            }
        },
        (ms, _) => { delays.Add(ms); return Task.CompletedTask; },
        p =>
        {
            lock (progress)
            {
                progress.Add(p);
            }

            if (p.Phase == MacroPhase.Executing)
            {
                firstProgress.TrySetResult(p);
            }
        },
        default,
        new Random(7));

    MacroProgress exec = await firstProgress.Task.WaitAsync(TimeSpan.FromSeconds(2));
    AssertEqual(1, exec.Step.RowNumber, "首个 Executing 应是第 1 行");
    AssertEqual(1, exec.StepNumber, "首个 Executing 步骤号为 1");
    AssertEqual(2, exec.TotalSteps, "TotalSteps 为 2");
    Assert(exec.DelayMs >= 800 && exec.DelayMs <= 900, $"Executing 进度应已携带本步随机延时（实际 {exec.DelayMs}）");
    Assert(!run.IsCompleted, "命令仍阻塞时 Runner 应保持执行中");
    AssertEqual(0, delays.Count, "命令尚未执行完时不应开始等待");

    gate.TrySetResult(true);
    await run.WaitAsync(TimeSpan.FromSeconds(3));

    AssertEqual(4, progress.Count, "两步各产生 Executing/Waiting 进度");
    AssertEqual(progress[0].DelayMs, progress[1].DelayMs, "第一步 Waiting 与 Executing 应使用同一随机值");
    AssertEqual(progress[0].DelayMs, delays[0], "第一步实际等待应使用 Executing 已显示的随机值");
    Assert(progress[2].DelayMs >= 50 && progress[2].DelayMs <= 60, $"第二步延时应在 [50,60] 内（实际 {progress[2].DelayMs}）");
    AssertEqual(progress[2].DelayMs, progress[3].DelayMs, "第二步 Waiting 与 Executing 应使用同一随机值");
    AssertEqual(progress[2].DelayMs, delays[1], "第二步实际等待应使用 Executing 已显示的随机值");
});

Add("29 RANDOM 组：组内每条命令随机顺序执行一次，然后继续组后面的行", async () =>
{
    var plan = MacroPlanner.Build(new[]
    {
        R(1, "echo A", "0", "0", "RANDOM"),
        R(2, "echo B", "0", "0", "RANDOM"),
        R(3, "echo C", "0", "0", "RANDOM"),
        R(4, "echo D", "0", "0"),
    }).Plan!;
    Assert(plan.Steps.Count == 4 && plan.HasRandomGroups, "应生成 4 步且含随机组");
    AssertSequenceEqual(new[] { 1, 1, 1, 0 }, plan.Steps.Select(s => s.RandomGroupId), "前三步同属随机组 1");
    AssertSequenceEqual(new[] { 3, 3, 3, -1 }, plan.Steps.Select(s => s.NextStepIndex), "随机组整体结束后才进入第 4 行");

    async Task<List<(int Row, string Command, int StepNumber, int TotalSteps)>> RunOnce(int seed)
    {
        var executed = new List<(int Row, string Command, int StepNumber, int TotalSteps)>();
        await MacroRunner.RunAsync(
            plan,
            (_, _) => Task.CompletedTask,
            (_, _) => Task.CompletedTask,
            p =>
            {
                if (p.Phase == MacroPhase.Executing)
                {
                    executed.Add((p.Step.RowNumber, p.Step.Command, p.StepNumber, p.TotalSteps));
                }
            },
            default,
            new Random(seed));
        return executed;
    }

    var first = await RunOnce(123);
    AssertEqual(4, first.Count, "应执行 4 条命令");
    AssertSequenceEqual(new[] { 1, 2, 3, 4 }, first.Select(e => e.StepNumber), "StepNumber 按实际执行顺序 1..4");
    Assert(first.All(e => e.TotalSteps == 4), "TotalSteps 为计划步骤总数 4");
    AssertEqual(4, first[3].Row, "随机组执行完后继续第 4 行");
    AssertEqual("echo D", first[3].Command, "最后执行组后的普通行");
    AssertSequenceEqual(new[] { 1, 2, 3 }, first.Take(3).Select(e => e.Row).OrderBy(n => n), "随机组内每行恰好执行一次");
    AssertSequenceEqual(new[] { "echo A", "echo B", "echo C" }, first.Take(3).Select(e => e.Command).OrderBy(c => c), "随机组内每条命令恰好执行一次");

    var same = await RunOnce(123);
    AssertSequenceEqual(first.Select(e => e.Row), same.Select(e => e.Row), "相同种子应得到相同的随机顺序");

    var distinct = new HashSet<string>();
    bool sawNonTableOrder = false;
    for (int seed = 0; seed < 300; seed++)
    {
        var executed = await RunOnce(seed);
        string order = string.Join(",", executed.Take(3).Select(e => e.Row));
        distinct.Add(order);
        if (order != "1,2,3")
        {
            sawNonTableOrder = true;
        }

        AssertEqual(4, executed[3].Row, "每次都在随机组后继续执行第 4 行");
        AssertSequenceEqual(new[] { 1, 2, 3 }, executed.Take(3).Select(e => e.Row).OrderBy(n => n), "每次组内每行各一次");
    }

    Assert(sawNonTableOrder, "随机顺序不应总是表格顺序");
    AssertEqual(6, distinct.Count, "3 个成员应能出现全部 6 种排列");
});

Add("30 RANDOM 组在循环中每次进入都重新随机（每次进入组内各执行一次）", async () =>
{
    var plan = MacroPlanner.Build(new[]
    {
        R(1, "", "", "", "_LOOP"),
        R(2, "echo A", "0", "0", "RANDOM"),
        R(3, "echo B", "0", "0", "RANDOM"),
        R(4, "echo C", "0", "0", "RANDOM"),
        R(5, "", "", "", "GOTO_LOOP"),
    }).Plan!;
    Assert(plan.IsLooping && plan.Steps.Count == 3, "应为 3 步循环计划");
    Assert(plan.Steps.All(s => s.RandomGroupId == 1 && s.NextStepIndex == 0), "随机组每次执行完回到组首");

    async Task<List<int>> RunTwoRounds(int seed)
    {
        using var cts = new CancellationTokenSource();
        var rows = new List<int>();
        int executions = 0;
        await AssertThrowsAsync<OperationCanceledException>(() => MacroRunner.RunAsync(
            plan,
            (_, _) =>
            {
                executions++;
                if (executions == 6)
                {
                    cts.Cancel();
                }

                return Task.CompletedTask;
            },
            (_, _) => Task.CompletedTask,
            p =>
            {
                if (p.Phase == MacroPhase.Executing)
                {
                    rows.Add(p.Step.RowNumber);
                }
            },
            cts.Token,
            new Random(seed)), "两轮后取消");
        return rows;
    }

    bool sawDifferentRounds = false;
    for (int seed = 0; seed < 80; seed++)
    {
        var rows = await RunTwoRounds(seed);
        AssertEqual(6, rows.Count, "两轮共执行 6 次");
        AssertSequenceEqual(new[] { 2, 3, 4 }, rows.Take(3).OrderBy(n => n), "第一轮组内每行各一次");
        AssertSequenceEqual(new[] { 2, 3, 4 }, rows.Skip(3).OrderBy(n => n), "第二轮组内每行各一次");
        if (!rows.Take(3).SequenceEqual(rows.Skip(3)))
        {
            sawDifferentRounds = true;
        }
    }

    Assert(sawDifferentRounds, "不同轮次重新随机，应出现两轮顺序不同的情况");
});

// =====================================================================
// 中英文切换测试
// =====================================================================

AddSync("31 中英文切换：字段名与校验提示随语言切换，切回中文恢复", () =>
{
    try
    {
        UiText.Language = UiLanguage.English;
        Assert(UiText.IsEnglish, "English 模式 IsEnglish 应为 true");
        AssertEqual("Command String", MacroField.Command, "英文 Command 字段名");
        AssertEqual("Min Wait", MacroField.Min, "英文 Min 字段名");
        AssertEqual("Max Wait", MacroField.Max, "英文 Max 字段名");
        AssertEqual("Jump Keyword", MacroField.Keyword, "英文 Jump Keyword 字段名");
        AssertEqual("Macro Steps", MacroField.MacroSteps, "英文 Macro Steps 字段名");

        var zero = MacroPlanner.Build(new[] { R(1, ""), R(2, "") });
        Assert(!zero.IsValid && zero.Errors.Count == 1, "英文模式仅有空白占位行应失败");
        AssertEqual(
            "Macro Steps: No executable steps: enter at least one non-blank command",
            zero.Errors[0].Display,
            "英文全局校验提示");

        var dup = MacroPlanner.Build(new[]
        {
            R(1, "echo a", keyword: "_loop"),
            R(2, "echo b", keyword: "_LOOP"),
            R(3, "echo c", keyword: "GOTO_LOOP"),
        });
        Assert(!dup.IsValid && dup.Errors.Count == 1, "英文重复 _LOOP 应失败");
        AssertEqual(
            "Row 2 · Jump Keyword: Jump keyword \"_LOOP\" is duplicated (already used on row 1; it can appear only once)",
            dup.Errors[0].Display,
            "英文重复 _LOOP 提示");

        AssertEqual(
            "Row 1 · Jump Keyword: Invalid jump keyword \"AAA\": only RANDOM, _LOOP, and GOTO_LOOP are allowed (leave blank for a normal row)",
            MacroPlanner.Build(new[] { R(1, "echo a", keyword: "AAA") }).Errors.Single().Display,
            "英文无效关键字提示");
        AssertEqual(
            "Row 1 · Jump Keyword: Jump keyword \"_LOOP\" has no matching \"GOTO_LOOP\" row (they must be used as a pair)",
            MacroPlanner.Build(new[] { R(1, "echo a", keyword: "_LOOP") }).Errors.Single().Display,
            "英文缺少 GOTO_LOOP 提示");
        AssertEqual(
            "Row 1 · Jump Keyword: Jump keyword \"GOTO_LOOP\" has no matching \"_LOOP\" row (they must be used as a pair)",
            MacroPlanner.Build(new[] { R(1, "echo a", keyword: "GOTO_LOOP") }).Errors.Single().Display,
            "英文缺少 _LOOP 提示");
        AssertEqual(
            "Row 1 · Command String: A RANDOM row must have a non-blank command",
            MacroPlanner.Build(new[] { R(1, "", keyword: "RANDOM") }).Errors.Single().Display,
            "英文 RANDOM 空命令提示");

        var waitErr = MacroPlanner.Build(new[] { R(1, "echo A", "abc", "-1") });
        Assert(!waitErr.IsValid, "英文等待校验失败");
        Assert(waitErr.Errors.Any(e => e.Display == "Row 1 · Min Wait: Min wait must be an integer (currently \"abc\")"), "英文最小等待整数提示：" + JoinErrors(waitErr));
        Assert(waitErr.Errors.Any(e => e.Display == "Row 1 · Max Wait: Max wait cannot be less than 0 (currently -1)"), "英文最大等待负数提示：" + JoinErrors(waitErr));

        var maxBlankInvalid = MacroPlanner.Build(new[] { R(1, "echo A", "1500", "") });
        Assert(!maxBlankInvalid.IsValid && maxBlankInvalid.Errors.Single().Message == "Max wait (1000) cannot be less than min wait (1500)", "英文空白最大等待比较提示：" + maxBlankInvalid.Errors.Single().Message);

        var loopErr = MacroPlanner.Build(new[]
        {
            R(1, "", "", "", "_LOOP"),
            R(2, "", "", "", "GOTO_LOOP"),
        });
        AssertEqual(
            "Jump Keyword: The loop (row 1 _LOOP to row 2 GOTO_LOOP) has no executable command",
            loopErr.Errors.Single().Display,
            "英文空循环提示");

        AssertEqual(
            "Row 2 · Jump Keyword: Jump keyword \"_LOOP\" must appear before \"GOTO_LOOP\" (\"GOTO_LOOP\" is on row 1)",
            MacroPlanner.Build(new[] { R(1, "echo a", keyword: "GOTO_LOOP"), R(2, "echo b", keyword: "_LOOP") }).Errors.Single().Display,
            "英文循环逆序提示");
    }
    finally
    {
        UiText.Language = UiLanguage.Chinese;
    }

    Assert(!UiText.IsEnglish, "切回中文 IsEnglish 应为 false");
    AssertEqual("跳转关键字", MacroField.Keyword, "中文跳转关键字字段名恢复");
    var zh = MacroPlanner.Build(new[] { R(1, ""), R(2, "") });
    AssertEqual("宏步骤：没有可执行的步骤：请至少填写一条非空命令", zh.Errors.Single().Display, "切回中文校验提示恢复");
});

AddSync("32 中英文切换：txt 表头随语言切换，导入兼容中英文表头，解析错误随语言", () =>
{
    var rows = new[] { R(1, "echo ok") };
    try
    {
        UiText.Language = UiLanguage.English;
        string englishText = MacroScriptFile.Serialize(rows);
        Assert(
            englishText.StartsWith("Command String,Min Wait(ms),Max Wait(ms),Jump Keyword\r\n", StringComparison.Ordinal),
            "英文模式导出英文表头：" + englishText.Split("\r\n")[0]);
        AssertEqual(MacroScriptFile.EnglishHeader, MacroScriptFile.Header, "英文 Header 属性");
        Assert(MacroScriptFile.Parse(englishText).IsSuccess, "英文表头导出文件可解析");
        Assert(MacroScriptFile.Parse(MacroScriptFile.ChineseHeader + "\r\necho ok,,,\r\n").IsSuccess, "英文模式下仍兼容中文表头");
        Assert(MacroScriptFile.Parse("Command String , Min Wait （ms） , Max Wait(ms) , Jump Keyword\r\necho ok,,,\r\n").IsSuccess, "英文表头容忍空格与全角括号");

        var empty = MacroScriptFile.Parse("");
        Assert(!empty.IsSuccess && empty.Errors.Single() == "The file is empty", "英文空文件错误：" + string.Join(" | ", empty.Errors));
        var noRows = MacroScriptFile.Parse(MacroScriptFile.EnglishHeader + "\r\n");
        Assert(!noRows.IsSuccess && noRows.Errors.Single() == "The file contains no macro steps", "英文只有表头错误：" + string.Join(" | ", noRows.Errors));
        var badCols = MacroScriptFile.Parse(MacroScriptFile.EnglishHeader + "\r\necho a,100,100\r\n");
        Assert(
            !badCols.IsSuccess && badCols.Errors.Single() == "Line 2: incorrect column count (expected 4 columns, got 3)",
            "英文列数错误提示：" + string.Join(" | ", badCols.Errors));
        var badHeader = MacroScriptFile.Parse("id,command\r\necho a,100,100,\r\n");
        Assert(
            !badHeader.IsSuccess && badHeader.Errors.Single().Contains("Line 1: missing or unrecognized header") && badHeader.Errors.Single().Contains(MacroScriptFile.EnglishHeader),
            "英文表头错误提示：" + string.Join(" | ", badHeader.Errors));
        var badQuotes = MacroScriptFile.Parse(MacroScriptFile.EnglishHeader + "\r\n\"echo 未闭合,100,100,\r\n");
        Assert(!badQuotes.IsSuccess && badQuotes.Errors.Single() == "Line 2: Unterminated double quote", "英文引号错误提示：" + string.Join(" | ", badQuotes.Errors));

        var newLineError = AssertThrows<InvalidOperationException>(
            () => MacroScriptFile.Serialize(new[] { R(1, "echo a\necho b", "100", "100") }),
            "英文模式换行字段导出失败");
        Assert(newLineError.Message.Contains("cannot contain line breaks"), "英文换行导出错误：" + newLineError.Message);

        string dir = Path.Combine(Path.GetTempPath(), "cmd_for_test_i18n_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var missingFile = AssertThrows<FileNotFoundException>(
                () => MacroScriptFile.Read(Path.Combine(dir, "nope.txt")),
                "英文模式读取不存在文件");
            AssertEqual("Macro script file not found", missingFile.Message, "英文文件不存在消息");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
    finally
    {
        UiText.Language = UiLanguage.Chinese;
    }

    Assert(
        MacroScriptFile.Serialize(rows).StartsWith("命令字符串,最小等待(ms),最大等待(ms),跳转关键字\r\n", StringComparison.Ordinal),
        "切回中文导出中文表头");
    Assert(MacroScriptFile.Parse("Command String,Min Wait(ms),Max Wait(ms),Jump Keyword\r\necho ok,,,\r\n").IsSuccess, "中文模式下兼容英文表头");
    var zhBadCols = MacroScriptFile.Parse(MacroScriptFile.ChineseHeader + "\r\necho a,100,100\r\n");
    Assert(
        !zhBadCols.IsSuccess && zhBadCols.Errors.Single() == "第 2 行：列数不正确（应为 4 列，实际为 3 列）",
        "切回中文解析错误恢复：" + string.Join(" | ", zhBadCols.Errors));
});

// =====================================================================
// 真实 cmd 会话集成测试（仅 Windows）
// =====================================================================

if (OperatingSystem.IsWindows())
{
    Add("33 CmdSession：执行命令、保持状态、中文编码、过滤结束标记", async () =>
    {
        using var session = new CmdSession();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var buffer = new OutputBuffer();
        session.Output += buffer.Append;
        session.Start();

        await session.ExecuteAsync(@"cd /d ""%TEMP%""", timeout.Token);
        buffer.Clear();
        await session.ExecuteAsync("cd", timeout.Token);
        string temp = Path.GetTempPath().TrimEnd('\\');
        Assert(buffer.Text.Contains(temp, StringComparison.OrdinalIgnoreCase), $"cd 状态未保留，输出：{buffer.Text}");

        await session.ExecuteAsync("set MSG=你好，世界", timeout.Token);
        buffer.Clear();
        await session.ExecuteAsync("echo %MSG%", timeout.Token);
        Assert(buffer.Text.Contains("你好，世界"), $"中文环境变量输出不正确：{buffer.Text}");
        Assert(!buffer.Text.Contains("__CMDMACRO_", StringComparison.Ordinal), "结束标记不应显示在终端输出中");

        buffer.Clear();
        await session.ExecuteAsync("echo first & echo second", timeout.Token);
        Assert(buffer.Text.Contains("first") && buffer.Text.Contains("second"), $"组合命令输出不完整：{buffer.Text}");

        for (int i = 0; i < 15; i++)
        {
            buffer.Clear();
            await session.ExecuteAsync($"echo item-{i}", timeout.Token);
            Assert(buffer.Text.Contains($"item-{i}"), $"第 {i} 条命令输出缺失：{buffer.Text}");
            Assert(!buffer.Text.Contains("__CMDMACRO_", StringComparison.Ordinal), "结束标记不应显示在终端输出中");
        }
    });

    Add("34 CmdSession：执行 exit 时等待中的命令报错并触发 Exited", async () =>
    {
        using var session = new CmdSession();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var buffer = new OutputBuffer();
        var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Output += buffer.Append;
        session.Exited += () => exited.TrySetResult(true);
        session.Start();

        await AssertThrowsAsync<CmdSessionExitedException>(
            () => session.ExecuteAsync("exit", timeout.Token),
            "exit 应中断等待中的宏命令");

        await exited.Task.WaitAsync(timeout.Token);
        Assert(!session.IsRunning, "exit 后会话应停止运行");
        Assert(buffer.Text.Contains("cmd 进程已退出"), $"应提示进程退出：{buffer.Text}");
    });

    Add("35 中英文切换：CmdSession 退出提示与异常随当前语言切换（真实 cmd）", async () =>
    {
        try
        {
            UiText.Language = UiLanguage.English;
            using var session = new CmdSession();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var buffer = new OutputBuffer();
            var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            session.Output += buffer.Append;
            session.Exited += () => exited.TrySetResult(true);
            session.Start();

            var ex = await AssertThrowsAsync<CmdSessionExitedException>(
                () => session.ExecuteAsync("exit", timeout.Token),
                "英文模式 exit 中断");
            await exited.Task.WaitAsync(timeout.Token);
            Assert(ex.Message.Contains("cmd process exited"), "英文退出异常消息：" + ex.Message);
            Assert(buffer.Text.Contains("[cmd process exited (exit code"), "英文终端退出提示：" + buffer.Text);
        }
        finally
        {
            UiText.Language = UiLanguage.Chinese;
        }
    });
}

// =====================================================================
// 串口命令 / 串口预检测试
// =====================================================================

AddSync("36 串口命令解析：SERIAL_HEX_ 十六进制字节与 SERIAL_ASCII_ 字符串（含空格需双引号包裹），非法十六进制/奇数位/空负载报错", () =>
{
    Assert(SerialCommandParser.HasSerialPrefix("SERIAL_HEX_01AD4F3E"), "SERIAL_HEX_ 前缀应识别为串口命令");
    Assert(SerialCommandParser.HasSerialPrefix("  serial_ascii_HELLO,WORLD  "), "前缀不区分大小写且忽略首尾空白");
    Assert(!SerialCommandParser.HasSerialPrefix("echo SERIAL_HEX_01"), "前缀不在命令开头时不视为串口命令");
    Assert(!SerialCommandParser.HasSerialPrefix(""), "空命令不是串口命令");
    Assert(!SerialCommandParser.HasSerialPrefix(null), "null 不是串口命令");

    Assert(SerialCommandParser.TryParse("SERIAL_HEX_01AD4F3E", out SerialCommand? hex, out string? hexErr), "SERIAL_HEX_ 应识别为串口命令");
    Assert(hexErr is null && hex is not null, "合法十六进制应解析成功：" + hexErr);
    AssertEqual(SerialPayloadKind.Hex, hex!.Kind, "负载类型");
    AssertEqual("01AD4F3E", hex.Payload, "十六进制负载文本");
    AssertSequenceEqual(new byte[] { 0x01, 0xAD, 0x4F, 0x3E }, hex.Bytes, "十六进制字节");

    Assert(SerialCommandParser.TryParse("  serial_hex_0a1b  ", out SerialCommand? lowerHex, out string? lowerErr), "小写前缀与十六进制字母应识别");
    Assert(lowerErr is null && lowerHex is not null, "小写十六进制应解析成功：" + lowerErr);
    AssertSequenceEqual(new byte[] { 0x0A, 0x1B }, lowerHex!.Bytes, "小写十六进制字节");
    AssertEqual("0a1b", lowerHex.Payload, "保留原始大小写负载文本");

    Assert(SerialCommandParser.TryParse("SERIAL_ASCII_HELLO,WORLD", out SerialCommand? ascii, out string? asciiErr), "SERIAL_ASCII_ 应识别为串口命令");
    Assert(asciiErr is null && ascii is not null, "合法 ASCII 应解析成功：" + asciiErr);
    AssertEqual(SerialPayloadKind.Ascii, ascii!.Kind, "ASCII 负载类型");
    AssertEqual("HELLO,WORLD", ascii.Payload, "ASCII 负载文本");
    AssertSequenceEqual(Encoding.ASCII.GetBytes("HELLO,WORLD"), ascii.Bytes, "ASCII 字节（原样发送，不自动追加换行）");
    AssertEqual(11, ascii.Bytes.Length, "ASCII 字节数");

    Assert(SerialCommandParser.TryParse("  serial_ascii_\"analogRead A1\"  ", out SerialCommand? quotedAscii, out string? quotedErr), "双引号包裹的 SERIAL_ASCII_ 应识别为串口命令");
    Assert(quotedErr is null && quotedAscii is not null, "含空格的引号字符串应解析成功：" + quotedErr);
    AssertEqual(SerialPayloadKind.Ascii, quotedAscii!.Kind, "引号 ASCII 负载类型");
    AssertEqual("analogRead A1", quotedAscii.Payload, "外层双引号不发送，仅发送引号内文本");
    AssertSequenceEqual(Encoding.ASCII.GetBytes("analogRead A1"), quotedAscii.Bytes, "含空格 ASCII 字节完整保留（不丢失 A1）");
    AssertEqual(13, quotedAscii.Bytes.Length, "analogRead A1 字节数");

    Assert(SerialCommandParser.TryParse("SERIAL_ASCII_\" analogRead A1 \"", out SerialCommand? paddedAscii, out string? paddedErr), "引号内的首尾空格应保留");
    Assert(paddedErr is null && paddedAscii is not null && paddedAscii.Payload == " analogRead A1 ", "引号内首尾空格原样发送：" + paddedErr);

    Assert(SerialCommandParser.TryParse("SERIAL_ASCII_\"say \"\"hi\"\"\"", out SerialCommand? escapedAscii, out string? escapedErr), "引号内两个双引号表示一个字面双引号");
    Assert(escapedErr is null && escapedAscii is not null && escapedAscii.Payload == "say \"hi\"", "双引号转义结果：" + escapedAscii?.Payload + " / " + escapedErr);

    Assert(SerialCommandParser.TryParse("SERIAL_ASCII_analogRead A1", out SerialCommand? unquotedSpace, out string? unquotedSpaceErr), "未加引号但含空格的 SERIAL_ASCII_ 仍按串口命令处理并报错");
    Assert(unquotedSpace is null && unquotedSpaceErr is not null, "未加引号的空格字符串应报错");
    Assert(unquotedSpaceErr!.Contains("双引号") && unquotedSpaceErr.Contains("SERIAL_ASCII_\"analogRead A1\""), "未加引号空格提示应引导使用双引号：" + unquotedSpaceErr);

    Assert(SerialCommandParser.TryParse("SERIAL_ASCII_\"analogRead A1", out SerialCommand? unclosedQuote, out string? unclosedErr), "缺少结束双引号应报错");
    Assert(unclosedQuote is null && unclosedErr is not null && unclosedErr.Contains("缺少结束双引号"), "缺少结束双引号提示：" + unclosedErr);

    Assert(SerialCommandParser.TryParse("SERIAL_ASCII_\"analogRead A1\"x", out SerialCommand? trailingAfterQuote, out string? trailingErr), "结束双引号后有多余内容应报错");
    Assert(trailingAfterQuote is null && trailingErr is not null && trailingErr.Contains("多余内容"), "结束双引号后多余内容提示：" + trailingErr);

    Assert(SerialCommandParser.TryParse("SERIAL_ASCII_\"\"", out SerialCommand? emptyQuoted, out string? emptyQuotedErr), "空引号字符串应报错");
    Assert(emptyQuoted is null && emptyQuotedErr is not null && emptyQuotedErr.Contains("不能为空"), "空引号字符串报错：" + emptyQuotedErr);

    Assert(SerialCommandParser.TryParse("SERIAL_ASCII_\"中文 A1\"", out SerialCommand? quotedNonAscii, out string? quotedNonAsciiErr), "引号内非 ASCII 字符应报错");
    Assert(quotedNonAscii is null && quotedNonAsciiErr is not null && quotedNonAsciiErr.Contains("ASCII"), "引号内非 ASCII 提示：" + quotedNonAsciiErr);

    Assert(!SerialCommandParser.TryParse("echo SERIAL_HEX_01", out SerialCommand? none, out string? noneErr), "普通 cmd 命令不是串口命令");
    Assert(none is null && noneErr is null, "非串口命令不返回错误");

    Assert(SerialCommandParser.TryParse("SERIAL_HEX_09DJ", out SerialCommand? badHex, out string? badHexErr), "非法十六进制仍按串口命令处理");
    Assert(badHex is null && badHexErr is not null, "SERIAL_HEX_09DJ 应报错");
    Assert(badHexErr!.Contains("09DJ") && badHexErr.Contains("不是有效的十六进制"), "非法十六进制提示应包含负载与原因：" + badHexErr);

    Assert(SerialCommandParser.TryParse("SERIAL_HEX_ABC", out SerialCommand? oddHex, out string? oddErr), "奇数位十六进制应校验");
    Assert(oddHex is null && oddErr is not null && oddErr.Contains("偶数") && oddErr.Contains("3"), "奇数位十六进制报长度必须为偶数：" + oddErr);

    Assert(SerialCommandParser.TryParse("SERIAL_HEX_", out SerialCommand? emptyHex, out string? emptyHexErr), "空十六进制负载应校验");
    Assert(emptyHex is null && emptyHexErr is not null && emptyHexErr.Contains("不能为空"), "空十六进制负载报错：" + emptyHexErr);

    Assert(SerialCommandParser.TryParse("SERIAL_ASCII_", out SerialCommand? emptyAscii, out string? emptyAsciiErr), "空 ASCII 负载应校验");
    Assert(emptyAscii is null && emptyAsciiErr is not null && emptyAsciiErr.Contains("不能为空"), "空 ASCII 负载报错：" + emptyAsciiErr);

    Assert(SerialCommandParser.TryParse("SERIAL_ASCII_HELLO世界", out SerialCommand? nonAscii, out string? nonAsciiErr), "非 ASCII 字符应校验");
    Assert(nonAscii is null && nonAsciiErr is not null && nonAsciiErr.Contains("ASCII"), "非 ASCII 字符报错：" + nonAsciiErr);
});

AddSync("37 串口号规范化：COM3/com3/COM03/3 → COM3，空白/格式错误/越界报错；默认 115200 8N1", () =>
{
    AssertEqual(115200, SerialPortSettings.DefaultBaudRate, "默认波特率");
    AssertEqual(8, SerialPortSettings.DataBits, "数据位");
    AssertEqual(1, SerialPortSettings.MinPortNumber, "最小串口号");
    AssertEqual(256, SerialPortSettings.MaxPortNumber, "最大串口号");

    foreach (string raw in new[] { "COM3", "com3", "COM03", "3", " 3 ", "  com003  " })
    {
        Assert(SerialPortSettings.TryNormalizePortName(raw, out string portName, out string? error), $"“{raw}”应识别为有效串口号");
        AssertEqual("COM3", portName, $"“{raw}”规范化结果");
        Assert(error is null, $"“{raw}”不应有错误");
    }

    Assert(SerialPortSettings.TryNormalizePortName("1", out string p1, out _) && p1 == "COM1", "1 → COM1");
    Assert(SerialPortSettings.TryNormalizePortName("COM256", out string p256, out _) && p256 == "COM256", "COM256 合法");

    Assert(!SerialPortSettings.TryNormalizePortName("", out _, out string? blankErr) && blankErr is not null && blankErr.Contains("不能为空"), "空白串口号报错：" + blankErr);
    Assert(!SerialPortSettings.TryNormalizePortName(null, out _, out string? nullErr) && nullErr is not null && nullErr.Contains("不能为空"), "null 串口号报错：" + nullErr);
    Assert(!SerialPortSettings.TryNormalizePortName("COM", out _, out string? comErr) && comErr is not null && comErr.Contains("格式无效"), "只有 COM 报格式无效：" + comErr);
    Assert(!SerialPortSettings.TryNormalizePortName("COMX", out _, out string? xErr) && xErr is not null && xErr.Contains("格式无效"), "非数字串口号报格式无效：" + xErr);
    Assert(!SerialPortSettings.TryNormalizePortName("-1", out _, out string? negErr) && negErr is not null && negErr.Contains("格式无效"), "负数串口号报格式无效：" + negErr);
    Assert(!SerialPortSettings.TryNormalizePortName("COM0", out _, out string? zeroErr) && zeroErr is not null && zeroErr.Contains("超出范围"), "COM0 报超出范围：" + zeroErr);
    Assert(!SerialPortSettings.TryNormalizePortName("257", out _, out string? bigErr) && bigErr is not null && bigErr.Contains("超出范围"), "257 报超出范围：" + bigErr);
});

AddSync("38 执行计划串口预检：只检查计划内步骤，RANDOM 组内按步骤检查，GOTO_LOOP 之后不可达行不检查", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "SERIAL_HEX_01AD4F3E", "10", "20", "RANDOM"),
        R(2, "SERIAL_HEX_09DJ", "10", "20", "RANDOM"),
        R(3, "SERIAL_ASCII_\"analogRead A1\"", "10", "20", "RANDOM"),
        R(4, "echo OK", "0", "0", "_LOOP"),
        R(5, "", "", "", "GOTO_LOOP"),
        R(6, "SERIAL_HEX_ZZ", "bad", "bad"),
    });
    Assert(result.IsValid && result.Plan is not null, "含串口命令与循环的计划应由规划器正常通过：" + JoinErrors(result));
    var plan = result.Plan!;
    AssertSequenceEqual(new[] { 1, 2, 3, 4 }, plan.Steps.Select(s => s.RowNumber), "计划步骤包含随机组三行与第 4 行");
    AssertSequenceEqual(new[] { 5, 6 }, plan.UnexecutedRowNumbers, "纯 GOTO_LOOP 标记行与之后不可达的第 6 行未执行");

    SerialPlanCheck check = SerialPlanInspector.Inspect(plan);
    Assert(check.UsesSerial, "应识别为使用了串口");
    AssertEqual(2, check.Commands.Count, "合法串口步骤数（第 1 行 HEX、第 3 行 ASCII）");
    AssertEqual(1, check.Errors.Count, "非法串口命令数（仅第 2 行 SERIAL_HEX_09DJ，不可达的第 6 行不检查）");
    ValidationIssue issue = check.Errors[0];
    Assert(issue.RowNumber == 2 && issue.Field == MacroField.Command, "串口语法错误定位第 2 行命令字符串：" + issue.Display);
    Assert(issue.Message.Contains("09DJ") && issue.Message.Contains("不是有效的十六进制"), "错误说明非法十六进制：" + issue.Message);

    AssertEqual(0, check.Commands[0].StepIndex, "第 1 行 HEX 步骤下标");
    AssertEqual(1, check.Commands[0].RowNumber, "第 1 行 HEX 行号");
    AssertEqual(SerialPayloadKind.Hex, check.Commands[0].Command.Kind, "第 1 行负载类型");
    AssertSequenceEqual(new byte[] { 0x01, 0xAD, 0x4F, 0x3E }, check.Commands[0].Command.Bytes, "第 1 行十六进制字节");

    AssertEqual(2, check.Commands[1].StepIndex, "第 3 行 ASCII 步骤下标（同行组内前有非法行）");
    AssertEqual(3, check.Commands[1].RowNumber, "第 3 行 ASCII 行号");
    AssertEqual(SerialPayloadKind.Ascii, check.Commands[1].Command.Kind, "第 3 行负载类型");
    AssertEqual("analogRead A1", check.Commands[1].Command.Payload, "第 3 行 ASCII 文本（外层双引号已去除）");
    AssertSequenceEqual(Encoding.ASCII.GetBytes("analogRead A1"), check.Commands[1].Command.Bytes, "第 3 行含空格 ASCII 字节");

    var plain = MacroPlanner.Build(new[] { R(1, "echo plain", "0", "0") });
    SerialPlanCheck plainCheck = SerialPlanInspector.Inspect(plain.Plan!);
    Assert(!plainCheck.UsesSerial, "纯 cmd 计划不使用串口");
    AssertEqual(0, plainCheck.Commands.Count, "纯 cmd 计划无串口步骤");
    AssertEqual(0, plainCheck.Errors.Count, "纯 cmd 计划无串口错误");
});

AddSync("39 串口打开失败报错（中英文）：不存在的串口抛出 SerialPortOpenException 并指出串口号；非法参数直接报错", () =>
{
    SerialPortOpenException zh = AssertThrows<SerialPortOpenException>(
        () => SerialPortConnection.Open("COM256"),
        "不存在的 COM256 应无法打开");
    AssertEqual("COM256", zh.PortName, "失败异常中的串口号");
    Assert(zh.ErrorCode != 0, "应带有 Win32 错误码");
    Assert(zh.Message.Contains("COM256") && zh.Message.Contains("无法打开"), "中文打开失败提示：" + zh.Message);

    SerialPortOpenException normalized = AssertThrows<SerialPortOpenException>(
        () => SerialPortConnection.Open("256"),
        "纯数字 256 应规范化为 COM256 后尝试打开");
    AssertEqual("COM256", normalized.PortName, "纯数字串口号规范化后的 PortName");

    AssertThrows<ArgumentException>(() => SerialPortConnection.Open("bad"), "非法串口号应抛出 ArgumentException");
    AssertThrows<ArgumentOutOfRangeException>(() => SerialPortConnection.Open("COM256", 0), "波特率 <= 0 应抛出 ArgumentOutOfRangeException");

    UiLanguage previous = UiText.Language;
    try
    {
        UiText.Language = UiLanguage.English;
        SerialPortOpenException en = AssertThrows<SerialPortOpenException>(
            () => SerialPortConnection.Open("COM256"),
            "英文模式下不存在的 COM256 应无法打开");
        Assert(en.Message.Contains("COM256") && en.Message.Contains("cannot be opened"), "英文打开失败提示：" + en.Message);

        Assert(SerialCommandParser.TryParse("SERIAL_HEX_09DJ", out _, out string? enHexErr) && enHexErr is not null && enHexErr.Contains("not valid hex"), "英文非法十六进制提示：" + enHexErr);
        Assert(SerialCommandParser.TryParse("SERIAL_ASCII_analogRead A1", out _, out string? enAsciiSpaceErr) && enAsciiSpaceErr is not null
            && enAsciiSpaceErr.Contains("contains spaces") && enAsciiSpaceErr.Contains("wrap it in double quotes"),
            "英文未加引号空格提示：" + enAsciiSpaceErr);
        Assert(SerialCommandParser.TryParse("SERIAL_ASCII_\"analogRead A1", out _, out string? enAsciiQuoteErr) && enAsciiQuoteErr is not null
            && enAsciiQuoteErr.Contains("missing its closing double quote"),
            "英文缺少结束双引号提示：" + enAsciiQuoteErr);
        Assert(!SerialPortSettings.TryNormalizePortName("", out _, out string? enPortErr) && enPortErr is not null && enPortErr.Contains("Cannot be blank"), "英文空串口号提示：" + enPortErr);
    }
    finally
    {
        UiText.Language = previous;
    }
});

AddSync("40 示例 1.txt（4 列）：11 行按表格顺序执行 4 条非空命令，空白占位行跳过", () =>
{
    var rows = new[]
    {
        R(1, "dir /p", "1000", "1500"),
        R(2, "", "", ""),
        R(3, "help", "500", "1500"),
        R(4, "cls", "100", "500"),
        R(5, "", "", ""),
        R(6, "", "", ""),
        R(7, "", "", ""),
        R(8, "date /t", "600", "1000"),
        R(9, "", "", ""),
        R(10, "", "", ""),
        R(11, "", "", ""),
    };

    var result = MacroPlanner.Build(rows);
    Assert(result.IsValid, "1.txt 应可直接运行：" + JoinErrors(result));
    var plan = result.Plan!;
    Assert(!plan.IsLooping, "1.txt 按顺序执行，不形成循环");
    AssertSequenceEqual(new[] { 1, 3, 4, 8 }, plan.Steps.Select(s => s.RowNumber), "按表格顺序执行 4 条非空命令");
    AssertSequenceEqual(new[] { "dir /p", "help", "cls", "date /t" }, plan.Steps.Select(s => s.Command), "执行命令顺序");
    AssertSequenceEqual(new[] { 1000, 500, 100, 600 }, plan.Steps.Select(s => s.MinMs), "最小等待");
    AssertSequenceEqual(new[] { 1500, 1500, 500, 1000 }, plan.Steps.Select(s => s.MaxMs), "最大等待");
    AssertSequenceEqual(new[] { 1, 2, 3, -1 }, plan.Steps.Select(s => s.NextStepIndex), "按表格顺序串联后继步骤下标");
    Assert(plan.Steps.Take(3).All(s => !s.IsLast) && plan.Steps[3].IsLast, "只有最后一步 IsLast");
    AssertSequenceEqual(new[] { 2, 5, 6, 7, 9, 10, 11 }, plan.UnexecutedRowNumbers, "7 行空白命令占位行未执行");

    string text = MacroScriptFile.Serialize(rows);
    var parsed = MacroScriptFile.Parse(text);
    Assert(parsed.IsSuccess && parsed.Rows.Count == 11, "4 列 1.txt 文本可导出并重新导入");
    var replanned = MacroPlanner.Build(parsed.Rows);
    Assert(replanned.IsValid && replanned.Plan!.Steps.Select(s => s.RowNumber).SequenceEqual(new[] { 1, 3, 4, 8 }), "重新导入后执行顺序一致");
});

Add("41 需求示例（宏脚本.txt）：第 2 行 _LOOP、最后一行 GOTO_LOOP，行 1 只执行一次，行 2→12 循环", async () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "dir /p", "200", "1000"),
        R(2, "cls", "0", "1000", "_LOOP"),
        R(3, "date /t", "600", "1000"),
        R(4, "echo aaa", "", "", "RANDOM"),
        R(5, "echo bbb", "", "", "RANDOM"),
        R(6, "echo ccc", "", "", "RANDOM"),
        R(7, "echo ddd", "", ""),
        R(8, "echo eee1", "", "", "RANDOM"),
        R(9, "echo eee2", "", "", "RANDOM"),
        R(10, "echo eee3", "", "", "RANDOM"),
        R(11, "echo fff", "", ""),
        R(12, "help", "", "", "GOTO_LOOP"),
    });
    Assert(result.IsValid && result.Plan is not null, "宏脚本.txt 示例应有效：" + JoinErrors(result));
    var plan = result.Plan!;
    Assert(plan.IsLooping, "应识别为循环计划");
    AssertSequenceEqual(new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 }, plan.Steps.Select(s => s.RowNumber), "12 行均为可执行步骤");
    AssertSequenceEqual(new[] { 1, 2, 3, 6, 6, 6, 7, 10, 10, 10, 11, 1 }, plan.Steps.Select(s => s.NextStepIndex), "行 1 只执行一次并进入行 2；两个随机组各自结束后进入下一行（各组内步骤共享组的出口）；行 12 help 后回到行 2（步骤下标 1）");
    AssertSequenceEqual(new[] { 0, 0, 0, 1, 1, 1, 0, 2, 2, 2, 0, 0 }, plan.Steps.Select(s => s.RandomGroupId), "两个连续 RANDOM 组分别编号 1、2");
    AssertEqual(1000, plan.Steps[11].MinMs, "GOTO_LOOP 行 help 空白最小等待默认 1000");
    AssertEqual(1000, plan.Steps[11].MaxMs, "GOTO_LOOP 行 help 空白最大等待默认 1000");
    Assert(plan.Steps.All(s => !s.IsLast), "循环计划没有最后一步");
    AssertEqual(0, plan.UnexecutedRowNumbers.Count, "所有行均执行");

    using var cts = new CancellationTokenSource();
    var log = new List<string>();
    var executedRows = new List<int>();
    int executions = 0;
    await AssertThrowsAsync<OperationCanceledException>(() => MacroRunner.RunAsync(
        plan,
        (command, _) =>
        {
            executions++;
            log.Add("exec:" + command);
            if (executions == 16)
            {
                cts.Cancel();
            }

            return Task.CompletedTask;
        },
        (ms, _) => { log.Add("wait:" + ms); return Task.CompletedTask; },
        p =>
        {
            if (p.Phase == MacroPhase.Executing)
            {
                executedRows.Add(p.Step.RowNumber);
            }
        },
        cts.Token,
        new Random(1)), "循环到停止");

    // 第一轮 12 条后回到第 2 行，第二轮前 4 条（行 2、3、4、5 中的随机组前两/三条，取决于随机顺序）执行后取消。
    AssertSequenceEqual(new[] { 1, 2, 3 }, executedRows.Take(3), "第 1、2、3 行按顺序执行且行 1 只出现一次");
    AssertSequenceEqual(new[] { 2, 3 }, executedRows.Skip(12).Take(2), "行 12 help 后回到行 2 再执行行 2、3");
    AssertSequenceEqual(new[] { 1, 2, 3 }, executedRows.Take(3), "第 1 轮从行 2 开始");
    AssertEqual(12, executedRows.Take(12).Distinct().Count(), "第 1 轮 12 行各执行一次");
    int helpIndex = log.IndexOf("exec:help");
    int helpWaitIndex = log.IndexOf("wait:1000", helpIndex);
    int secondClsIndex = log.IndexOf("exec:cls", helpIndex + 1);
    Assert(helpIndex >= 0 && helpWaitIndex > helpIndex && secondClsIndex > helpWaitIndex, "help 执行后先完成默认 1000 ms 等待，再跳回 _LOOP 行 cls");
    Assert(log.Take(helpIndex + 2).Count(s => s == "exec:dir /p") == 1, "行 1 在第一轮只执行一次");
    Assert(executedRows.Count(r => r == 1) == 1, "行 1 不参与循环");
});

// =====================================================================
// 日志文件测试
// =====================================================================

AddSync("42 终端日志文件：按本地时间 年-月-日-小时-分钟-秒钟.log 命名，UTF-8 BOM + 追加原样文本（含 SERIAL_HEX_ 串口命令原文）、即时刷新、同秒复用追加", () =>
{
    var local = new DateTime(2026, 12, 26, 9, 8, 7, DateTimeKind.Local);
    AssertEqual("2026-12-26-09-08-07.log", TerminalLogFile.BuildFileName(local), "日志文件名格式（年-月-日-小时-分钟-秒钟.log）");
    AssertEqual("2026-01-02-03-04-05.log", TerminalLogFile.BuildFileName(new DateTime(2026, 1, 2, 3, 4, 5)), "月/日/时/分/秒个位数补零");

    string dir = Path.Combine(Path.GetTempPath(), "cmd_for_test_log_" + Guid.NewGuid().ToString("N"));
    try
    {
        using (TerminalLogFile log = TerminalLogFile.Create(dir, local))
        {
            AssertEqual(Path.Combine(dir, "2026-12-26-09-08-07.log"), log.FilePath, "日志完整路径位于指定目录");
            Assert(File.Exists(log.FilePath), "创建后日志文件立即存在");
            log.Append("第一行 > echo 你好\r\n");
            log.Append("你好\r\n");
            log.Append("SERIAL_HEX_089ABC\n");
            log.Append("");
            log.Append(null);
            byte[] bytes = ReadBytesShared(log.FilePath);
            Assert(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, "日志文件为带 BOM 的 UTF-8");
            AssertEqual("第一行 > echo 你好\r\n你好\r\nSERIAL_HEX_089ABC\n", ReadLogShared(log.FilePath), "未关闭时即可读取（自动刷新），写入内容原样保存（含 SERIAL_HEX_ 原文，空文本忽略）");
        }

        using (TerminalLogFile again = TerminalLogFile.Create(dir, local))
        {
            again.Append("第二次记录\n");
            AssertEqual(Path.Combine(dir, "2026-12-26-09-08-07.log"), again.FilePath, "同秒日志路径相同");
            AssertEqual("第一行 > echo 你好\r\n你好\r\nSERIAL_HEX_089ABC\n第二次记录\n", ReadLogShared(again.FilePath), "同秒再次开启追加到同一文件");
        }

        using (TerminalLogFile next = TerminalLogFile.Create(dir, local.AddSeconds(1)))
        {
            next.Append("下一秒\n");
            AssertEqual("2026-12-26-09-08-08.log", Path.GetFileName(next.FilePath), "下一秒生成新的日志文件名");
            AssertEqual("下一秒\n", ReadLogShared(next.FilePath), "新日志文件只包含本次记录");
        }

        AssertEqual("第一行 > echo 你好\r\n你好\r\nSERIAL_HEX_089ABC\n第二次记录\n", File.ReadAllText(Path.Combine(dir, "2026-12-26-09-08-07.log"), Encoding.UTF8), "新文件不影响旧日志内容");
        AssertEqual(2, Directory.GetFiles(dir, "*.log").Length, "不同秒数生成两个日志文件");
    }
    finally
    {
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    AssertThrows<ArgumentException>(() => TerminalLogFile.Create("   ", local), "空白目录应抛出 ArgumentException");
    AssertThrows<ArgumentException>(() => TerminalLogFile.Create(null!, local), "null 目录应抛出 ArgumentException");
});

// =====================================================================
// 运行测试
// =====================================================================

int passed = 0;
int failed = 0;
foreach (var (name, run) in tests)
{
    try
    {
        await run();
        passed++;
        Console.WriteLine($"PASS  {name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.WriteLine($"FAIL  {name}");
        Console.WriteLine($"      {ex.Message}");
    }
}

Console.WriteLine();
Console.WriteLine($"测试完成：通过 {passed}，失败 {failed}，共 {tests.Count}");
return failed == 0 ? 0 : 1;

sealed class OutputBuffer
{
    private readonly object _lock = new();
    private readonly StringBuilder _builder = new();

    public void Append(string text)
    {
        lock (_lock)
        {
            _builder.Append(text);
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _builder.Clear();
        }
    }

    public string Text
    {
        get
        {
            lock (_lock)
            {
                return _builder.ToString();
            }
        }
    }
}
