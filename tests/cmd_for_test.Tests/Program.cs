using System.Text;
using CmdForTest.Core;

Console.OutputEncoding = Encoding.UTF8;

var tests = new List<(string Name, Func<Task> Run)>();
void Add(string name, Func<Task> run) => tests.Add((name, run));
void AddSync(string name, Action run) => tests.Add((name, () => { run(); return Task.CompletedTask; }));

static MacroRowData R(
    int row,
    string id,
    string command = "echo x",
    string min = "1000",
    string max = "1000",
    string next = "-1") => new()
    {
        RowNumber = row,
        Id = id,
        Command = command,
        Min = min,
        Max = max,
        Next = next,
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

static void AssertThrows<TException>(Action action, string label) where TException : Exception
{
    try
    {
        action();
    }
    catch (TException)
    {
        return;
    }

    throw new Exception($"{label}: 期望抛出 {typeof(TException).Name}，但没有抛出");
}

// =====================================================================
// 校验 / 计划生成测试
// =====================================================================

AddSync("01 基本链 1→2→3，按顺序生成步骤", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "1", "  echo A  ", "100", "200", "2"),
        R(2, "2", "echo B", "0", "0", "3"),
        R(3, "3", "echo C", "1000", "1000", "-1"),
    });

    Assert(result.IsValid && result.Plan is not null, "应该是有效计划");
    var plan = result.Plan!;
    AssertSequenceEqual(new[] { 1, 2, 3 }, plan.Steps.Select(s => s.Id), "执行顺序");
    AssertSequenceEqual(new[] { "echo A", "echo B", "echo C" }, plan.Steps.Select(s => s.Command), "命令文本（应 trim）");
    AssertSequenceEqual(new[] { 100, 0, 1000 }, plan.Steps.Select(s => s.MinMs), "Min");
    AssertSequenceEqual(new[] { 200, 0, 1000 }, plan.Steps.Select(s => s.MaxMs), "Max");
    Assert(plan.Steps[2].IsLast && !plan.Steps[0].IsLast, "只有最后一步 IsLast 为 true");
    Assert(!plan.IsLooping, "普通链不是循环计划");
    AssertEqual(0, plan.UnreferencedRowNumbers.Count, "未引用行数");
});

AddSync("02 缺少编号 1 时取最小可用正编号，默认编号 0 不执行", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "0", "", "", "", ""),          // 默认编号 0：不执行、不校验、不参与起点
        R(2, "2", "echo two", next: "5"),
        R(3, "5", "echo five", next: "-1"),
        R(4, "9", "echo never", next: "-1"),
    });

    Assert(result.IsValid, "应该有效");
    var plan = result.Plan!;
    AssertSequenceEqual(new[] { 2, 5 }, plan.Steps.Select(s => s.Id), "执行顺序");
    AssertSequenceEqual(new[] { 1, 4 }, plan.UnreferencedRowNumbers, "未引用行（含编号 0）");
});

AddSync("03 “下一个编号”显式跳转时跳过未引用行", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo one", next: "3"),
        R(2, "2", "echo skipped", next: "-1"),
        R(3, "3", "echo three", next: "-1"),
    });

    Assert(result.IsValid, "应该有效");
    AssertSequenceEqual(new[] { 1, 3 }, result.Plan!.Steps.Select(s => s.Id), "执行顺序");
    AssertSequenceEqual(new[] { 2 }, result.Plan!.UnreferencedRowNumbers, "未引用行");
});

AddSync("04 指向缺失编号时自动落到下一个更大的可用编号", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo one", next: "2"),   // 2 不存在 → 下一个可用是 3
        R(2, "3", "echo three", next: "9"), // 9 不存在 → 下一个可用是 5
        R(3, "5", "echo five", next: "-1"),
    });

    Assert(result.IsValid, "应该有效");
    AssertSequenceEqual(new[] { 1, 3, 5 }, result.Plan!.Steps.Select(s => s.Id), "执行顺序");
    AssertEqual(0, result.Plan!.UnreferencedRowNumbers.Count, "未引用行数");
});

AddSync("05 指向缺失编号且后面没有更大编号时报错", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo one", next: "5"), // 5 不存在 → 下一个可用是 2
        R(2, "2", "echo two", next: "3"), // 3 不存在 → 后面没有更大的正编号
    });

    Assert(!result.IsValid, "应该失败");
    AssertEqual(1, result.Errors.Count, "错误数量");
    var error = result.Errors[0];
    AssertEqual(2, error.RowNumber, "错误行号");
    AssertEqual(MacroField.Next, error.Field, "错误字段");
    Assert(error.Message.Contains("没有比编号 2 更大的可用编号"), "错误信息应说明无后继编号：" + error.Message);
});

AddSync("06 重复编号：全局报错并列出所有重复行", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "1", next: "2"),
        R(2, "2", next: "-1"),
        R(3, "1", next: "-1"),
        R(4, "2", next: "-1"),
    });

    Assert(!result.IsValid, "应该失败");
    var idErrors = result.Errors.Where(e => e.Field == MacroField.Id).ToList();
    AssertEqual(2, idErrors.Count, "重复编号错误数量");
    Assert(idErrors.Any(e => e.Message.Contains("编号 1 重复") && e.Message.Contains("第 1 行、第 3 行")), "编号 1 重复信息");
    Assert(idErrors.Any(e => e.Message.Contains("编号 2 重复") && e.Message.Contains("第 2 行、第 4 行")), "编号 2 重复信息");
    Assert(idErrors.All(e => e.RowNumber is null), "重复编号是全局错误，不绑定单一行");
});

AddSync("07 计划命令组中命令/等待/下一个编号空白：逐项报错，未引用行不报错", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo a", "1000", "1000", "2"),
        R(2, "2", "", "", "", ""),
        R(3, "3", "", "", "", ""), // 不可达，不应参与校验
    });

    Assert(!result.IsValid, "应该失败");
    AssertEqual(4, result.Errors.Count, "错误数量");
    Assert(result.Errors.All(e => e.RowNumber == 2), "所有错误都应指向第 2 行");
    Assert(result.Errors.Any(e => e.Field == MacroField.Command && e.Message.Contains("不能为空")), "命令空白");
    Assert(result.Errors.Any(e => e.Field == MacroField.Min && e.Message.Contains("不能为空")), "最小等待空白");
    Assert(result.Errors.Any(e => e.Field == MacroField.Max && e.Message.Contains("不能为空")), "最大等待空白");
    Assert(result.Errors.Any(e => e.Field == MacroField.Next && e.Message.Contains("不能为空")), "下一个编号空白");
});

AddSync("08 未引用行允许空白，仅提示未执行", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "1", "dir", next: "-1"),
        R(2, "0", "", "", "", ""), // 默认编号 0 始终未引用
        R(3, "2", "", "", "", ""), // 正编号但不可达
    });

    Assert(result.IsValid, "应该有效");
    AssertEqual(1, result.Plan!.Steps.Count, "执行步骤数");
    AssertSequenceEqual(new[] { 2, 3 }, result.Plan!.UnreferencedRowNumbers, "未引用行");
});

AddSync("09 等待/下一个编号格式、范围与 D>=C 校验", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo a", "abc", "1000", "2"),
        R(2, "2", "echo b", "500", "100", "3"),
        R(3, "3", "echo c", "1000", "abc", "4"),
        R(4, "4", "echo d", "0", "0", "-2"),
    });

    Assert(!result.IsValid, "应该失败");
    AssertEqual(4, result.Errors.Count, "错误数量");
    Assert(result.Errors.Any(e => e.RowNumber == 1 && e.Field == MacroField.Min), "第 1 行最小等待非法");
    Assert(result.Errors.Any(e => e.RowNumber == 2 && e.Field == MacroField.Max && e.Message.Contains("不能小于")), "第 2 行最大等待<最小等待");
    Assert(result.Errors.Any(e => e.RowNumber == 3 && e.Field == MacroField.Max), "第 3 行最大等待非法");
    Assert(result.Errors.Any(e => e.RowNumber == 4 && e.Field == MacroField.Next), "第 4 行下一个编号=-2 非法");
});

AddSync("10 负数等待、负数编号、非整数/空白编号", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo a", "-1", "1000", "2"),
        R(2, "2", "echo b", "1000", "-5", "-1"),
        R(3, "-1", "echo c"),
        R(4, "abc", "echo d"),
        R(5, "", "echo e"),
    });

    Assert(!result.IsValid, "应该失败");
    Assert(result.Errors.All(e => e.Field == MacroField.Id), "编号非法时应先返回编号列错误");
    AssertEqual(3, result.Errors.Count, "编号列错误数量");
    Assert(result.Errors.Any(e => e.RowNumber == 3 && e.Message.Contains("大于或等于 0")), "负数编号");
});

AddSync("11 负数等待单独报错（编号均合法时进入遍历）", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo a", "-1", "1000", "2"),
        R(2, "2", "echo b", "1000", "-5", "-1"),
    });

    Assert(!result.IsValid, "应该失败");
    AssertEqual(2, result.Errors.Count, "错误数量");
    Assert(result.Errors.Any(e => e.RowNumber == 1 && e.Field == MacroField.Min && e.Message.Contains("不能小于 0")), "最小等待为负");
    Assert(result.Errors.Any(e => e.RowNumber == 2 && e.Field == MacroField.Max && e.Message.Contains("不能小于 0")), "最大等待为负");
});

AddSync("12 循环引用允许执行：1→2→3→1 生成循环计划", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "1", next: "2"),
        R(2, "2", next: "3"),
        R(3, "3", next: "1"),
    });

    Assert(result.IsValid, "循环引用应校验通过");
    var plan = result.Plan!;
    Assert(plan.IsLooping, "应标记为循环计划");
    AssertSequenceEqual(new[] { 1, 2, 3 }, plan.Steps.Select(s => s.Id), "执行步骤（首次到达顺序）");
    AssertSequenceEqual(new[] { 2, 3, 1 }, plan.Steps.Select(s => s.ResolvedNextId), "实际跳转目标");
    Assert(plan.Steps.All(s => !s.IsLast), "循环计划中不应有结束步骤");
    AssertEqual(0, plan.UnreferencedRowNumbers.Count, "未引用行数");
});

AddSync("13 自循环允许执行，不可达行空白不参与校验", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "1", next: "1"),
        R(2, "2", "", "", "", ""),
    });

    Assert(result.IsValid, "自循环应校验通过");
    var plan = result.Plan!;
    Assert(plan.IsLooping, "应标记为循环计划");
    AssertSequenceEqual(new[] { 1 }, plan.Steps.Select(s => s.Id), "执行步骤");
    AssertEqual(1, plan.Steps[0].ResolvedNextId, "自循环目标");
    AssertSequenceEqual(new[] { 2 }, plan.UnreferencedRowNumbers, "未引用行（不可达行空白不报错）");
});

AddSync("14 没有步骤时报错", () =>
{
    var result = MacroPlanner.Build(Array.Empty<MacroRowData>());
    Assert(!result.IsValid, "应该失败");
    Assert(result.Errors.Count == 1 && result.Errors[0].Message.Contains("至少需要一条命令"), "空步骤提示");
});

AddSync("15 重复编号即使出现在未引用行也报错", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "0", "echo a", next: "-1"),
        R(2, "0", "", "", "", ""),
    });

    Assert(!result.IsValid, "应该失败");
    Assert(result.Errors.Any(e => e.Field == MacroField.Id && e.Message.Contains("编号 0 重复")), "未引用行也参与编号唯一性检查");
});

AddSync("16 默认编号 0 不执行：只有编号 0 时提示没有可执行步骤，不报命令空白", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "0", "", "", "", ""),
    });

    Assert(!result.IsValid, "应该失败");
    AssertEqual(1, result.Errors.Count, "错误数量");
    var error = result.Errors[0];
    AssertEqual(null, error.RowNumber, "属于全局问题");
    AssertEqual(MacroField.Id, error.Field, "错误字段为编号");
    Assert(error.Message.Contains("没有可执行的步骤") && error.Message.Contains("编号 0 不会执行"), "提示编号 0 不执行：" + error.Message);
    Assert(!error.Display.Contains("不能为空"), "默认编号 0 的命令空白不应被校验");
});

AddSync("17 显式“下一个编号”为 0 时报错（编号从 1 开始）", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo one", next: "0"),
        R(2, "0", "echo zero", next: "-1"),
    });

    Assert(!result.IsValid, "应该失败");
    AssertEqual(1, result.Errors.Count, "错误数量");
    var error = result.Errors[0];
    AssertEqual(1, error.RowNumber, "错误行号");
    AssertEqual(MacroField.Next, error.Field, "错误字段");
    Assert(error.Message.Contains("不能为 0") && error.Message.Contains("编号从 1 开始"), "提示不能指向 0：" + error.Message);
});

AddSync("18 Min=Max、含中文和特殊符号的命令合法", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo 你好 && echo 世界 | findstr 世界", "1500", "1500", "-1"),
    });

    Assert(result.IsValid, "应该有效");
    var step = result.Plan!.Steps.Single();
    AssertEqual("echo 你好 && echo 世界 | findstr 世界", step.Command, "命令文本");
    AssertEqual(1500, step.MinMs, "Min");
    AssertEqual(1500, step.MaxMs, "Max");
});

// =====================================================================
// 执行器测试（不启动真实 cmd）
// =====================================================================

Add("19 Runner 按顺序执行，并且每一步（含最后一步）后等待", async () =>
{
    var plan = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo A", "100", "100", "2"),
        R(2, "2", "echo B", "200", "200", "3"),
        R(3, "3", "echo C", "0", "0", "-1"),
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
    AssertSequenceEqual(new[] { 0, 100, 0, 200, 0, 0 }, progress.Select(p => p.DelayMs), "进度等待时长");
    AssertSequenceEqual(new[] { 1, 1, 2, 2, 3, 3 }, progress.Select(p => p.StepNumber), "进度步骤号");
});

AddSync("20 NextDelay 闭区间随机（包含 min 和 max 端点）", () =>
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

    bool threw = false;
    try { MacroRunner.NextDelay(rng, 10, 5); }
    catch (ArgumentOutOfRangeException) { threw = true; }
    Assert(threw, "max < min 应抛出异常");
});

Add("21 Runner 在等待阶段被取消后不再执行下一步", async () =>
{
    var plan = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo A", "10", "10", "2"),
        R(2, "2", "echo B", "10", "10", "3"),
        R(3, "3", "echo C", "10", "10", "-1"),
    }).Plan!;

    using var cts = new CancellationTokenSource();
    int executed = 0;

    await AssertThrowsAsync<OperationCanceledException>(() => MacroRunner.RunAsync(
        plan,
        (_, _) => { executed++; return Task.CompletedTask; },
        (_, _) => { cts.Cancel(); return Task.CompletedTask; },
        cancellationToken: cts.Token), "取消执行");

    AssertEqual(1, executed, "取消后不应继续执行");
});

// =====================================================================
// 真实 cmd 会话集成测试（仅 Windows）
// =====================================================================

if (OperatingSystem.IsWindows())
{
    Add("22 CmdSession：执行命令、保持状态、中文编码、过滤结束标记", async () =>
    {
        using var session = new CmdSession();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var buffer = new OutputBuffer();
        session.Output += buffer.Append;
        session.Start();

        // 1) cd 状态保留
        await session.ExecuteAsync(@"cd /d ""%TEMP%""", timeout.Token);
        buffer.Clear();
        await session.ExecuteAsync("cd", timeout.Token);
        string temp = Path.GetTempPath().TrimEnd('\\');
        Assert(buffer.Text.Contains(temp, StringComparison.OrdinalIgnoreCase), $"cd 状态未保留，输出：{buffer.Text}");

        // 2) 环境变量 + 中文（回显只显示 %MSG%，所以输出里出现中文可同时验证输入/输出编码）
        await session.ExecuteAsync("set MSG=你好，世界", timeout.Token);
        buffer.Clear();
        await session.ExecuteAsync("echo %MSG%", timeout.Token);
        Assert(buffer.Text.Contains("你好，世界"), $"中文环境变量输出不正确：{buffer.Text}");
        Assert(!buffer.Text.Contains("__CMDMACRO_", StringComparison.Ordinal), "结束标记不应显示在终端输出中");

        // 3) 组合命令、重定向
        buffer.Clear();
        await session.ExecuteAsync("echo first & echo second", timeout.Token);
        Assert(buffer.Text.Contains("first") && buffer.Text.Contains("second"), $"组合命令输出不完整：{buffer.Text}");

        // 4) 连续多条命令：每条都能等到各自的标记
        for (int i = 0; i < 15; i++)
        {
            buffer.Clear();
            await session.ExecuteAsync($"echo item-{i}", timeout.Token);
            Assert(buffer.Text.Contains($"item-{i}"), $"第 {i} 条命令输出缺失：{buffer.Text}");
            Assert(!buffer.Text.Contains("__CMDMACRO_", StringComparison.Ordinal), "结束标记不应显示在终端输出中");
        }
    });

    Add("23 CmdSession：执行 exit 时等待中的命令报错并触发 Exited", async () =>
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
}

// =====================================================================
// 宏脚本 txt 导出 / 导入测试
// =====================================================================

AddSync("24 宏脚本导出/解析：表头、特殊字符、空白与空字段往返一致", () =>
{
    var rows = new[]
    {
        R(1, "1", "echo 你好, \"世界\"", "100", "200", "2"),
        R(2, "2", "  echo 前后空白  ", "0", "0", "-1"),
        R(3, "0", "", "", "", ""),
    };

    string text = MacroScriptFile.Serialize(rows);
    string[] lines = text.Split("\r\n");
    AssertEqual(5, lines.Length, "序列化行数（表头 + 3 行 + 末尾空串）");
    AssertEqual(MacroScriptFile.Header, lines[0], "首行表头");
    AssertEqual("1,\"echo 你好, \"\"世界\"\"\",100,200,2", lines[1], "逗号和双引号字段按 CSV 规则加引号转义");
    AssertEqual("2,\"  echo 前后空白  \",0,0,-1", lines[2], "首尾空白字段加引号保留");
    AssertEqual("0,,,,", lines[3], "空字段以连续逗号表示");
    Assert(text.EndsWith("\r\n", StringComparison.Ordinal), "行尾使用 CRLF");

    var parsed = MacroScriptFile.Parse(text);
    Assert(parsed.IsSuccess && parsed.Errors.Count == 0, "解析应成功：" + string.Join(" | ", parsed.Errors));
    AssertEqual(3, parsed.Rows.Count, "解析行数");
    AssertSequenceEqual(new[] { "1", "2", "0" }, parsed.Rows.Select(r => r.Id), "编号");
    AssertSequenceEqual(new[] { "echo 你好, \"世界\"", "  echo 前后空白  ", "" }, parsed.Rows.Select(r => r.Command), "命令原文");
    AssertSequenceEqual(new[] { "100", "0", "" }, parsed.Rows.Select(r => r.Min), "最小等待");
    AssertSequenceEqual(new[] { "200", "0", "" }, parsed.Rows.Select(r => r.Max), "最大等待");
    AssertSequenceEqual(new[] { "2", "-1", "" }, parsed.Rows.Select(r => r.Next), "下一个编号");
    AssertSequenceEqual(new[] { 1, 2, 3 }, parsed.Rows.Select(r => r.RowNumber), "行号重新从 1 开始");

    // BOM、LF 换行、空行以及表头全角括号、空格容忍
    string relaxed = "\uFEFF\r\n  编号 , 命令字符串,最小等待（ms）, 最大等待 (ms) ,下一个编号\r\n\r\n1,echo a,100,100,-1\r\n\r\n";
    var parsedRelaxed = MacroScriptFile.Parse(relaxed);
    Assert(parsedRelaxed.IsSuccess, "宽松表头/空行/LF 应可解析：" + string.Join(" | ", parsedRelaxed.Errors));
    AssertEqual(1, parsedRelaxed.Rows.Count, "宽松解析行数");
    AssertEqual("echo a", parsedRelaxed.Rows[0].Command, "普通字段去首尾空格");
});

AddSync("25 宏脚本解析：空文件、表头错误、列数错误、引号错误逐行报错", () =>
{
    var empty = MacroScriptFile.Parse("");
    Assert(!empty.IsSuccess && empty.Errors.Single().Contains("文件内容为空"), "空文件提示");

    var headerOnly = MacroScriptFile.Parse(MacroScriptFile.Header + "\r\n");
    Assert(!headerOnly.IsSuccess && headerOnly.Errors.Single().Contains("没有宏步骤"), "只有表头提示");

    var badHeader = MacroScriptFile.Parse("id,command\r\n1,echo a\r\n");
    Assert(!badHeader.IsSuccess && badHeader.Errors.Single().Contains("第 1 行") && badHeader.Errors.Single().Contains("表头"), "表头错误提示");

    var badColumns = MacroScriptFile.Parse(MacroScriptFile.Header + "\r\n1,echo a,100,100\r\n1,echo b,100,100,-1,extra\r\n");
    Assert(!badColumns.IsSuccess && badColumns.Errors.Count == 2, "两行列数错误");
    Assert(badColumns.Errors[0].Contains("第 2 行") && badColumns.Errors[0].Contains("4 列"), "第 2 行少列：" + badColumns.Errors[0]);
    Assert(badColumns.Errors[1].Contains("第 3 行") && badColumns.Errors[1].Contains("6 列"), "第 3 行多列：" + badColumns.Errors[1]);

    var badQuotes = MacroScriptFile.Parse(
        MacroScriptFile.Header + "\r\n" +
        "1,\"echo 未闭合,100,100,-1\r\n" +
        "1,\"echo\"多余,100,100,-1\r\n" +
        "1,ec\"ho,100,100,-1\r\n" +
        "1,echo ok,100,100,-1\r\n");
    Assert(!badQuotes.IsSuccess, "引号错误应失败");
    AssertEqual(3, badQuotes.Errors.Count, "引号错误数量");
    Assert(badQuotes.Errors[0].Contains("第 2 行") && badQuotes.Errors[0].Contains("双引号未闭合"), "未闭合引号");
    Assert(badQuotes.Errors[1].Contains("第 3 行") && badQuotes.Errors[1].Contains("多余字符"), "引号后多余字符");
    Assert(badQuotes.Errors[2].Contains("第 4 行") && badQuotes.Errors[2].Contains("未用双引号包裹"), "未包裹字段内引号");
});

AddSync("26 宏脚本文件读写：UTF-8 BOM、UTF-16 与导入后直接参与执行规划", () =>
{
    string dir = Path.Combine(Path.GetTempPath(), "cmd_for_test_script_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        string exportPath = Path.Combine(dir, "宏脚本.txt");
        var rows = new[]
        {
            R(1, "0", "", "", "", ""),
            R(2, "1", "echo 你好, \"世界\"", "100", "200", "2"),
            R(3, "2", "set ORDER=AB", "0", "0", "3"),
            R(4, "3", "echo %ORDER%", "50", "50", "-1"),
        };
        MacroScriptFile.Write(exportPath, rows);

        byte[] bytes = File.ReadAllBytes(exportPath);
        Assert(bytes.Length > 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, "导出文件应带 UTF-8 BOM（记事本可正确识别中文）");
        Assert(File.ReadAllText(exportPath, Encoding.UTF8).Contains("echo 你好, \"\"世界\"\"", StringComparison.Ordinal), "导出文件包含转义后的中文与引号");

        string readBack = MacroScriptFile.Read(exportPath);
        var parsed = MacroScriptFile.Parse(readBack);
        Assert(parsed.IsSuccess, "文件读回并解析成功：" + string.Join(" | ", parsed.Errors));
        AssertEqual(4, parsed.Rows.Count, "导入行数");

        var planResult = MacroPlanner.Build(parsed.Rows);
        Assert(planResult.IsValid, "导入的步骤应可直接通过宏校验：" + string.Join(" | ", planResult.Errors.Select(e => e.Display)));
        AssertSequenceEqual(new[] { 1, 2, 3 }, planResult.Plan!.Steps.Select(s => s.Id), "导入后执行顺序（编号 0 不执行）");
        AssertEqual("echo 你好, \"世界\"", planResult.Plan!.Steps[0].Command, "导入命令原文保留");
        AssertSequenceEqual(new[] { 1 }, planResult.Plan!.UnreferencedRowNumbers, "默认编号 0 行未引用");

        string utf16Path = Path.Combine(dir, "utf16.txt");
        string scriptText = MacroScriptFile.Header + "\r\n1,echo 中文,0,0,-1\r\n";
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

AddSync("27 宏脚本导出：字段包含换行符时拒绝导出", () =>
{
    var rows = new[]
    {
        R(1, "1", "echo a\necho b", "100", "100", "-1"),
        R(2, "2", "echo ok", "100", "100", "1"),
    };
    AssertThrows<InvalidOperationException>(() => MacroScriptFile.Serialize(rows), "命令包含换行符");
});

AddSync("28 循环可与缺失编号回落组合，循环步骤仍逐项校验", () =>
{
    // 1 的“下一个编号”=5 缺失 → 回落 2；2 → 1 形成循环；第 3 行不可达。
    var loop = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo one", "10", "20", "5"),
        R(2, "2", "echo two", "30", "40", "1"),
        R(3, "3", "", "", "", ""),
    });
    Assert(loop.IsValid, "缺失编号回落进入循环应有效：" + string.Join(" | ", loop.Errors.Select(e => e.Display)));
    Assert(loop.Plan!.IsLooping, "应标记为循环计划");
    AssertSequenceEqual(new[] { 1, 2 }, loop.Plan!.Steps.Select(s => s.Id), "执行步骤");
    AssertSequenceEqual(new[] { 5, 1 }, loop.Plan!.Steps.Select(s => s.NextId), "原始下一个编号保留");
    AssertSequenceEqual(new[] { 2, 1 }, loop.Plan!.Steps.Select(s => s.ResolvedNextId), "回落后的跳转目标");
    AssertSequenceEqual(new[] { 3 }, loop.Plan!.UnreferencedRowNumbers, "未引用行");

    // 局部回环：1 → 2 → 3 → 2，只有 2、3 构成循环，1 是入口步骤。
    var partial = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo one", "0", "0", "2"),
        R(2, "2", "echo two", "0", "0", "3"),
        R(3, "3", "echo three", "0", "0", "2"),
    });
    Assert(partial.IsValid && partial.Plan!.IsLooping, "局部回环应有效并标记循环");
    AssertSequenceEqual(new[] { 1, 2, 3 }, partial.Plan!.Steps.Select(s => s.Id), "局部回环步骤");
    AssertSequenceEqual(new[] { 2, 3, 2 }, partial.Plan!.Steps.Select(s => s.ResolvedNextId), "局部回环目标");

    // 循环中的步骤同样严格校验：空白命令仍报错。
    var invalid = MacroPlanner.Build(new[]
    {
        R(1, "1", "", "100", "100", "2"),
        R(2, "2", "echo two", "100", "100", "1"),
    });
    Assert(!invalid.IsValid, "循环内步骤空白命令应失败");
    Assert(invalid.Errors.Any(e => e.RowNumber == 1 && e.Field == MacroField.Command), "错误定位第 1 行命令");

    // 缺失编号且末尾无更大编号仍报错，与是否允许循环无关。
    var missing = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo one", "0", "0", "2"),
        R(2, "2", "echo two", "0", "0", "9"),
    });
    Assert(!missing.IsValid, "缺失编号且无更大编号应失败");
    Assert(missing.Errors.Single().RowNumber == 2 && missing.Errors.Single().Field == MacroField.Next, "错误定位第 2 行下一个编号");
});

Add("29 Runner 循环执行 1→2→1 直到取消，进度编号持续递增", async () =>
{
    var plan = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo A", "100", "100", "2"),
        R(2, "2", "echo B", "200", "200", "1"),
    }).Plan!;
    Assert(plan.IsLooping, "应生成循环计划");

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
        new Random(7)), "循环执行取消");

    AssertSequenceEqual(
        new[] { "exec:echo A", "wait:100", "exec:echo B", "wait:200", "exec:echo A", "wait:100", "exec:echo B", "wait:200", "exec:echo A" },
        log,
        "循环执行/等待顺序（第 5 次执行后取消，不再等待）");
    AssertEqual(9, progress.Count, "进度回调次数（5 次执行 + 4 次等待）");
    AssertSequenceEqual(new[] { 1, 1, 2, 2, 3, 3, 4, 4, 5 }, progress.Select(p => p.StepNumber), "累计执行序号持续递增");
    AssertSequenceEqual(
        new[] { MacroPhase.Executing, MacroPhase.Waiting, MacroPhase.Executing, MacroPhase.Waiting, MacroPhase.Executing, MacroPhase.Waiting, MacroPhase.Executing, MacroPhase.Waiting, MacroPhase.Executing },
        progress.Select(p => p.Phase),
        "进度阶段");
    Assert(progress.All(p => p.TotalSteps == 2), "总步骤数固定为 2");
});

Add("30 Runner 循环在等待阶段被取消后立即停止", async () =>
{
    var plan = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo A", "50", "50", "2"),
        R(2, "2", "echo B", "50", "50", "1"),
    }).Plan!;
    Assert(plan.IsLooping, "应生成循环计划");

    using var cts = new CancellationTokenSource();
    int executed = 0;
    int waited = 0;

    await AssertThrowsAsync<OperationCanceledException>(() => MacroRunner.RunAsync(
        plan,
        (_, _) => { executed++; return Task.CompletedTask; },
        (_, _) =>
        {
            waited++;
            if (waited == 3)
            {
                cts.Cancel();
            }

            return Task.CompletedTask;
        },
        cancellationToken: cts.Token), "循环等待阶段取消");

    AssertEqual(3, executed, "取消后不再继续执行下一轮命令");
    AssertEqual(3, waited, "等待次数（取消时正在等待第 3 条命令）");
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
