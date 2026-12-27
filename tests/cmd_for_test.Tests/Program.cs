using System.Diagnostics;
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

AddSync("02 默认编号 0 空白占位行不执行；缺少编号 1 时取最小可用正编号", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "0", "", "", "", ""),          // 默认编号 0 且命令空白：占位行，不执行、不校验、不参与起点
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

AddSync("06 重复编号：只执行最上面一行，其余同编号行跳过并计为未执行", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo 1", "", "", ""),
        R(2, "2", "echo 2", "", "", ""),
        R(3, "3", "echo 3", "", "", ""),
        R(4, "4", "echo 4", "", "", ""),
        R(5, "5", "echo 5 first", "", "", ""),
        R(6, "5", "echo 5 second", "", "", ""),
        R(7, "5", "echo 5 third", "", "", ""),
        R(8, "6", "echo 6", "", "", ""),
        R(9, "7", "echo 7", "", "", ""),
    });

    Assert(result.IsValid, "重复编号应允许执行：" + string.Join(" | ", result.Errors.Select(e => e.Display)));
    var plan = result.Plan!;
    AssertSequenceEqual(new[] { 1, 2, 3, 4, 5, 6, 7 }, plan.Steps.Select(s => s.Id), "3 个编号 5 只执行一次，随后继续 6、7");
    AssertEqual("echo 5 first", plan.Steps.Single(s => s.Id == 5).Command, "重复编号 5 执行最上面一行的命令");
    AssertSequenceEqual(new[] { 6, 7 }, plan.UnreferencedRowNumbers, "其余两行编号 5 跳过并计为未执行");
    Assert(plan.Steps.Take(6).All(s => !s.IsLast) && plan.Steps[6].IsLast, "最后一步编号 7 空白后继正常结束");

    // 显式跳到重复编号时同样解析到最上面一行，其后按空白默认继续下一个编号。
    var explicitJump = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo one", next: "5"),
        R(2, "5", "echo five top", "", "", ""),
        R(3, "5", "echo five skipped", "", "", ""),
        R(4, "6", "echo six", "", "", ""),
    });
    Assert(explicitJump.IsValid, "显式跳到重复编号应有效：" + string.Join(" | ", explicitJump.Errors.Select(e => e.Display)));
    AssertSequenceEqual(new[] { 1, 5, 6 }, explicitJump.Plan!.Steps.Select(s => s.Id), "显式跳转执行顺序");
    AssertSequenceEqual(new[] { "echo one", "echo five top", "echo six" }, explicitJump.Plan!.Steps.Select(s => s.Command), "显式跳转命令");
    AssertSequenceEqual(new[] { 3 }, explicitJump.Plan!.UnreferencedRowNumbers, "被跳过的重复行");

    // 最上面一行即使未填命令也会被选中校验，后续重复的合法命令不会替代它。
    var firstInvalid = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo start", next: "2"),
        R(2, "2", "", "", "", "-1"),
        R(3, "2", "echo duplicate valid", "", "", "-1"),
    });
    Assert(!firstInvalid.IsValid, "首行重复编号命令空白应报错");
    var firstError = firstInvalid.Errors.Single();
    Assert(firstError.RowNumber == 2 && firstError.Field == MacroField.Command, "错误定位最上面一行重复编号");
});

AddSync("07 计划命令组中命令/非法的等待与下一个编号逐项报错，未引用行不报错", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo a", "1000", "1000", "2"),
        R(2, "2", "", "abc", "-1", "-2"),
        R(3, "3", "", "", "", ""), // 不可达，不应参与校验
    });

    Assert(!result.IsValid, "应该失败");
    AssertEqual(4, result.Errors.Count, "错误数量");
    Assert(result.Errors.All(e => e.RowNumber == 2), "所有错误都应指向第 2 行");
    Assert(result.Errors.Any(e => e.Field == MacroField.Command && e.Message.Contains("不能为空")), "命令空白");
    Assert(result.Errors.Any(e => e.Field == MacroField.Min && e.Message.Contains("必须是整数")), "最小等待非整数");
    Assert(result.Errors.Any(e => e.Field == MacroField.Max && e.Message.Contains("不能小于 0")), "最大等待为负");
    Assert(result.Errors.Any(e => e.Field == MacroField.Next && e.Message.Contains("只能为 -1")), "下一个编号小于 -1");
});

AddSync("08 未引用行允许空白，仅提示未执行", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "1", "dir", next: "-1"),
        R(2, "0", "", "", "", ""), // 编号 0 且命令空白：占位行，始终未引用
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

AddSync("10 小于 -1 的负数/非整数编号报错；-1 表示跳过不报错；空白编号按编号 0 处理且不报错", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo a", "-1", "1000", "2"),
        R(2, "2", "echo b", "1000", "-5", "-1"),
        R(3, "-2", "echo c"),
        R(4, "abc", "echo d"),
        R(5, "", "echo e"),
        R(6, "   ", "echo f"),
        R(7, "-1", "echo skipped", "bad", "bad", "bad"),
    });

    Assert(!result.IsValid, "应该失败");
    Assert(result.Errors.All(e => e.Field == MacroField.Id), "编号非法时应先返回编号列错误");
    AssertEqual(2, result.Errors.Count, "编号列错误数量（-1 跳过行与空白/空格编号不算错误）");
    Assert(result.Errors.Any(e => e.RowNumber == 3 && e.Message.Contains("大于或等于 -1") && e.Message.Contains("-1 表示跳过")), "小于 -1 的负数编号");
    Assert(result.Errors.Any(e => e.RowNumber == 4 && e.Message.Contains("必须是整数")), "非整数编号");
    Assert(result.Errors.All(e => e.RowNumber != 5 && e.RowNumber != 6 && e.RowNumber != 7), "空白/空格编号与 -1 跳过编号不报错");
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

AddSync("15 多行编号 0 空白命令占位跳过；重复正编号允许且只执行最上面一行", () =>
{
    // 编号 0 且命令空白（含默认占位行）可有多行，全部直接跳过；空白的“下一个编号”按 1→2→3→4 依次执行，4 之后无更大编号则正常结束。
    var valid = MacroPlanner.Build(new[]
    {
        R(1, "1", "dir /p", "", "", ""),
        R(2, "3", "date/t", "", "", ""),
        R(3, "2", "cls", "", "", ""),
        R(4, "0", "", "", "", ""),
        R(5, "0", "", "", "", ""),
        R(6, "0", "", "", "", ""),
        R(7, "4", "help", "", "", ""),
    });

    Assert(valid.IsValid, "多行编号 0 应直接跳过、不报重复：" + string.Join(" | ", valid.Errors.Select(e => e.Display)));
    var plan = valid.Plan!;
    AssertSequenceEqual(new[] { 1, 2, 3, 4 }, plan.Steps.Select(s => s.Id), "按空白默认按 1→2→3→4 执行");
    AssertSequenceEqual(new[] { "dir /p", "cls", "date/t", "help" }, plan.Steps.Select(s => s.Command), "命令顺序");
    AssertSequenceEqual(new[] { 2, 3, 4, 5 }, plan.Steps.Select(s => s.NextId), "空白默认编号 + 1");
    AssertSequenceEqual(new[] { 2, 3, 4, -1 }, plan.Steps.Select(s => s.ResolvedNextId), "4 之后无更大编号，空白默认正常结束");
    Assert(plan.Steps.Take(3).All(s => !s.IsLast) && plan.Steps[3].IsLast, "只有最后一步 IsLast");
    AssertSequenceEqual(new[] { 4, 5, 6 }, plan.UnreferencedRowNumbers, "三行编号 0 均列为未引用（直接跳过）");

    // 多个编号 0 不会出现在重复编号告警中。
    var zeroOnly = MacroPlanner.Build(new[]
    {
        R(1, "0", "", "", "", ""),
        R(2, "0", "", "", "", ""),
    });
    Assert(!zeroOnly.IsValid, "只有编号 0 时仍提示没有可执行步骤");
    Assert(zeroOnly.Errors.All(e => e.Field == MacroField.Id && !e.Message.Contains("重复")), "编号 0 不报重复：" + string.Join(" | ", zeroOnly.Errors.Select(e => e.Display)));
    AssertEqual(1, zeroOnly.Errors.Count, "只返回一条没有可执行步骤的提示");

    // 编号 >= 1 重复时允许执行：只执行最上面一行，其余同编号行（即使内容空白）跳过且不参与校验。
    var positiveDup = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo start", "", "", "5"),
        R(2, "0", "", "", "", ""),
        R(3, "5", "echo dup first", "", "", "-1"),
        R(4, "5", "", "", "", ""),
    });
    Assert(positiveDup.IsValid, "正编号重复应允许执行且被跳过的重复行不校验：" + string.Join(" | ", positiveDup.Errors.Select(e => e.Display)));
    AssertSequenceEqual(new[] { 1, 5 }, positiveDup.Plan!.Steps.Select(s => s.Id), "重复正编号只执行一次");
    AssertSequenceEqual(new[] { "echo start", "echo dup first" }, positiveDup.Plan!.Steps.Select(s => s.Command), "重复正编号执行最上面一行的命令");
    AssertSequenceEqual(new[] { 2, 4 }, positiveDup.Plan!.UnreferencedRowNumbers, "编号 0 行与被跳过的重复行列为未执行");
});

AddSync("16 编号 0 空白命令占位行不执行：没有非空命令时提示没有可执行步骤，不报命令空白或重复", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "0", "", "", "", ""),
        R(2, "0", "", "", "", ""),
        R(3, "", "", "", "", ""),
        R(4, "   ", "   ", "bad", "bad", "bad"),
    });

    Assert(!result.IsValid, "应该失败");
    AssertEqual(1, result.Errors.Count, "错误数量");
    var error = result.Errors[0];
    AssertEqual(null, error.RowNumber, "属于全局问题");
    AssertEqual(MacroField.Id, error.Field, "错误字段为编号");
    Assert(error.Message.Contains("没有可执行的步骤") && error.Message.Contains("请至少填写一条非空命令"), "提示没有可执行的非空命令：" + error.Message);
    Assert(!error.Display.Contains("不能为空"), "编号 0 空白命令占位行的命令空白不应被校验");
});

AddSync("17 “下一个编号”为 0 合法：回到第一条可执行编号 0 步骤形成循环；无编号 0 步骤时按缺失编号回落或报错", () =>
{
    var loop = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo one", next: "0"),
        R(2, "0", "echo zero", next: "-1"),
        R(3, "0", "", "", "", ""),
    });

    Assert(loop.IsValid, "下一个编号为 0 应有效：" + string.Join(" | ", loop.Errors.Select(e => e.Display)));
    var plan = loop.Plan!;
    Assert(plan.IsLooping, "1 → 0 → 1 应标记为循环计划");
    AssertSequenceEqual(new[] { 0, 1 }, plan.Steps.Select(s => s.Id), "编号 0 步骤先执行，再执行编号 1");
    AssertSequenceEqual(new[] { "echo zero", "echo one" }, plan.Steps.Select(s => s.Command), "执行命令");
    AssertSequenceEqual(new[] { 1, 0 }, plan.Steps.Select(s => s.ResolvedNextId), "编号 0 之后接正编号起点 1，编号 1 回跳到编号 0");
    AssertSequenceEqual(new[] { 1, 0 }, plan.Steps.Select(s => s.NextStepIndex), "后继步骤下标形成循环");
    Assert(plan.Steps.All(s => !s.IsLast), "循环计划中不应有结束步骤");
    AssertSequenceEqual(new[] { 3 }, plan.UnreferencedRowNumbers, "编号 0 空白占位行未引用");

    // 不存在可执行的编号 0 步骤时，下一个编号 0 按缺失编号处理：有更大正编号则回落，没有则报错。
    var fallback = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo one", next: "0"),
        R(2, "3", "echo three", next: "-1"),
    });
    Assert(fallback.IsValid, "没有编号 0 步骤时显式 0 应按缺失编号回落到更大正编号：" + string.Join(" | ", fallback.Errors.Select(e => e.Display)));
    AssertSequenceEqual(new[] { 1, 3 }, fallback.Plan!.Steps.Select(s => s.Id), "回落到编号 3");
    AssertSequenceEqual(new[] { 3, -1 }, fallback.Plan!.Steps.Select(s => s.ResolvedNextId), "解析后的后继");

    var missing = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo one", next: "0"),
    });
    Assert(!missing.IsValid, "没有编号 0 步骤且无更大正编号时显式 0 应报错");
    var error = missing.Errors.Single();
    Assert(error.RowNumber == 1 && error.Field == MacroField.Next, "错误定位第 1 行下一个编号");
    Assert(error.Message.Contains("编号 0 不存在") && error.Message.Contains("没有比编号 1 更大的可用编号可继续"), "显式缺失编号 0 的错误信息：" + error.Message);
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
    AssertSequenceEqual(
        new[] { 100, 100, 200, 200, 0, 0 },
        progress.Select(p => p.DelayMs),
        "进度等待时长（Executing 时已携带本步随机值，Waiting 沿用同一值）");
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
            R(2, "1", "echo 你好, \"世界\"", "", "", ""),
            R(3, "2", "set ORDER=AB", "", "", "3"),
            R(4, "3", "echo %ORDER%", "50", "", "-1"),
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
        AssertSequenceEqual(new[] { 1, 2, 3 }, planResult.Plan!.Steps.Select(s => s.Id), "导入后执行顺序（命令空白的编号 0 占位行不执行；空白下一个编号默认编号 + 1）");
        AssertSequenceEqual(new[] { 2, 3, -1 }, planResult.Plan!.Steps.Select(s => s.ResolvedNextId), "导入后跳转目标");
        AssertSequenceEqual(new[] { 1000, 1000, 50 }, planResult.Plan!.Steps.Select(s => s.MinMs), "导入后最小等待（空白默认 1000）");
        AssertSequenceEqual(new[] { 1000, 1000, 1000 }, planResult.Plan!.Steps.Select(s => s.MaxMs), "导入后最大等待（空白默认 1000）");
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
// 空白默认值（等待 = 1000 ms；下一个编号 = 当前编号 + 1）测试
// =====================================================================

AddSync("31 空白等待按 1000 ms，空白“下一个编号”按当前编号 + 1 连续执行", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "0", "", "", "", ""), // 编号 0 且命令空白：占位行，不执行
        R(2, "1", "echo A", "", "", ""),
        R(3, "2", "echo B", "  ", " ", ""),
        R(4, "3", "echo C", "500", "", "-1"),
    });

    Assert(result.IsValid, "空白默认值应有效：" + string.Join(" | ", result.Errors.Select(e => e.Display)));
    var plan = result.Plan!;
    AssertSequenceEqual(new[] { 1, 2, 3 }, plan.Steps.Select(s => s.Id), "执行顺序");
    AssertSequenceEqual(new[] { 1000, 1000, 500 }, plan.Steps.Select(s => s.MinMs), "最小等待实际值（空白=1000，半空白按空白）");
    AssertSequenceEqual(new[] { 1000, 1000, 1000 }, plan.Steps.Select(s => s.MaxMs), "最大等待实际值（空白=1000）");
    AssertSequenceEqual(new[] { 2, 3, -1 }, plan.Steps.Select(s => s.NextId), "NextId（空白解析为当前编号 + 1）");
    AssertSequenceEqual(new[] { 2, 3, -1 }, plan.Steps.Select(s => s.ResolvedNextId), "跳转目标");
    Assert(!plan.Steps[0].IsLast && !plan.Steps[1].IsLast && plan.Steps[2].IsLast, "只有 -1 结束");
    AssertSequenceEqual(new[] { 1 }, plan.UnreferencedRowNumbers, "默认编号 0 行未引用");

    // 最大等待留空=1000，若显式最小等待=1500，则最大等待 1000 < 最小等待 1500，应报错。
    var maxBlankInvalid = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo A", "1500", "", "-1"),
    });
    Assert(!maxBlankInvalid.IsValid, "显式最小等待 1500 > 空白最大等待 1000 应失败");
    var error1 = maxBlankInvalid.Errors.Single();
    Assert(error1.RowNumber == 1 && error1.Field == MacroField.Max, "错误定位最大等待");
    Assert(error1.Message.Contains("最大等待（1000）不能小于最小等待（1500）"), "提示空白最大等待按 1000：" + error1.Message);

    // 最小等待留空=1000，显式最大等待=500 应报错。
    var minBlankInvalid = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo A", "", "500", "-1"),
    });
    Assert(!minBlankInvalid.IsValid, "空白最小等待 1000 > 显式最大等待 500 应失败");
    var error2 = minBlankInvalid.Errors.Single();
    Assert(error2.RowNumber == 1 && error2.Field == MacroField.Max, "错误定位最大等待");
    Assert(error2.Message.Contains("最大等待（500）不能小于最小等待（1000）"), "提示空白最小等待按 1000：" + error2.Message);
});

AddSync("32 空白“下一个编号”缺失时沿用回落规则；末尾无更大编号正常结束，显式缺失仍报错", () =>
{
    // 1 空白 → 2 缺失 → 回落到 3；3 空白 → 4 缺失 → 回落到 5；5 显式 -1 结束。
    var fallback = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo one", "10", "10", ""),
        R(2, "3", "echo three", "10", "10", " "),
        R(3, "5", "echo five", "10", "10", "-1"),
    });
    Assert(fallback.IsValid, "空白默认 + 缺失回落应有效：" + string.Join(" | ", fallback.Errors.Select(e => e.Display)));
    AssertSequenceEqual(new[] { 1, 3, 5 }, fallback.Plan!.Steps.Select(s => s.Id), "执行顺序");
    AssertSequenceEqual(new[] { 2, 4, -1 }, fallback.Plan!.Steps.Select(s => s.NextId), "空白解析后的请求编号");
    AssertSequenceEqual(new[] { 3, 5, -1 }, fallback.Plan!.Steps.Select(s => s.ResolvedNextId), "回落后的跳转目标");

    // 空白默认 2，但 2 不存在且没有比编号 1 更大的可用编号：空白默认视为正常结束。
    var blankEnd = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo one", "", "", ""),
        R(2, "0", "", "", "", ""),
        R(3, "0", "", "", "", ""),
    });
    Assert(blankEnd.IsValid, "空白默认到末尾无更大编号应正常结束：" + string.Join(" | ", blankEnd.Errors.Select(e => e.Display)));
    var endStep = blankEnd.Plan!.Steps.Single();
    AssertEqual(1, endStep.Id, "执行步骤编号");
    AssertEqual(2, endStep.NextId, "空白默认请求的下一个编号（1 + 1）");
    AssertEqual(-1, endStep.ResolvedNextId, "无后继时解析为结束");
    Assert(endStep.IsLast, "最后一步 IsLast 为 true");
    Assert(!blankEnd.Plan!.IsLooping, "不是循环计划");

    // 显式填写一个不存在且后面没有更大编号的目标：仍按原规则报错（空白默认才自动结束）。
    var explicitMissing = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo one", "", "", "9"),
    });
    Assert(!explicitMissing.IsValid, "显式缺失且无更大编号应报错");
    var missingError = explicitMissing.Errors.Single();
    Assert(missingError.RowNumber == 1 && missingError.Field == MacroField.Next, "显式缺失错误定位第 1 行下一个编号");
    Assert(missingError.Message.Contains("编号 9 不存在") && missingError.Message.Contains("没有比编号 1 更大的可用编号可继续"), "显式缺失错误信息：" + missingError.Message);

    // 空白默认 + 循环：1 空白→2，2 显式→1。
    var loop = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo A", "", "", ""),
        R(2, "2", "echo B", "", "", "1"),
    });
    Assert(loop.IsValid && loop.Plan!.IsLooping, "空白默认 1→2 与显式 2→1 应形成循环计划");
    AssertSequenceEqual(new[] { 2, 1 }, loop.Plan!.Steps.Select(s => s.ResolvedNextId), "循环跳转目标");

    // 当前编号为 int.MaxValue 时，空白默认 + 1 超出整数范围，且后面没有更大编号：按空白默认正常结束，不回绕。
    var overflow = MacroPlanner.Build(new[]
    {
        R(1, "2147483647", "echo max", "", "", ""),
    });
    Assert(overflow.IsValid, "空白默认溢出且无更大编号应正常结束：" + string.Join(" | ", overflow.Errors.Select(e => e.Display)));
    var overflowStep = overflow.Plan!.Steps.Single();
    AssertEqual(-1, overflowStep.NextId, "溢出时空白默认没有有效目标编号");
    AssertEqual(-1, overflowStep.ResolvedNextId, "溢出时解析为结束");
    Assert(overflowStep.IsLast, "溢出时最后一步 IsLast");
});

Add("33 Runner 执行空白默认值计划：每步等待 1000 ms 并按编号 + 1 前进", async () =>
{
    var plan = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo A", "", "", ""),
        R(2, "2", "echo B", "", "", "-1"),
    }).Plan!;
    Assert(plan.Steps.Count == 2 && plan.Steps[0].MinMs == 1000 && plan.Steps[0].MaxMs == 1000, "计划使用 1000 ms");

    var log = new List<string>();
    await MacroRunner.RunAsync(
        plan,
        (command, _) => { log.Add("exec:" + command); return Task.CompletedTask; },
        (ms, _) => { log.Add("wait:" + ms); return Task.CompletedTask; },
        cancellationToken: default,
        random: new Random(1));

    AssertSequenceEqual(
        new[] { "exec:echo A", "wait:1000", "exec:echo B", "wait:1000" },
        log,
        "空白等待与空白下一个编号执行结果");
});

// =====================================================================
// 暂停 / 继续测试
// =====================================================================

Add("34 Pause 阻塞 Runner 步骤，Resume 后继续；暂停中取消立即结束", async () =>
{
    var plan = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo A", "0", "0", "2"),
        R(2, "2", "echo B", "0", "0", "-1"),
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

    // 暂停中取消（停止）应立即结束等待中的 Runner。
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

Add("35 MacroPauseController.DelayAsync 暂停冻结剩余等待，继续后补足；暂停中取消立即结束", async () =>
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

    // 暂停中取消应让 DelayAsync 立即结束，而不是等继续。
    pause.Pause();
    using var cts2 = new CancellationTokenSource();
    Task canceledDelay = pause.DelayAsync(500, cts2.Token);
    await Task.Delay(60);
    Assert(!canceledDelay.IsCompleted, "暂停中的等待应保持挂起");
    cts2.Cancel();
    await AssertThrowsAsync<OperationCanceledException>(() => canceledDelay, "暂停中的等待取消应抛出取消异常");
    pause.Resume();
});

Add("36 Runner 在命令执行前生成随机延时并随 Executing 进度返回（命令执行期间即可显示）", async () =>
{
    var plan = MacroPlanner.Build(new[]
    {
        R(1, "1", "echo A", "800", "900", "2"),
        R(2, "2", "echo B", "50", "60", "-1"),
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
    AssertEqual(1, exec.Step.Id, "首个 Executing 应是编号 1");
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

// =====================================================================
// 中英文切换测试
// =====================================================================

AddSync("37 中英文切换：校验字段名与校验提示随语言切换，切回中文恢复", () =>
{
    try
    {
        UiText.Language = UiLanguage.English;
        Assert(UiText.IsEnglish, "English 模式 IsEnglish 应为 true");
        AssertEqual("ID", MacroField.Id, "英文 ID 字段名");
        AssertEqual("Command String", MacroField.Command, "英文 Command 字段名");
        AssertEqual("Min Wait", MacroField.Min, "英文 Min 字段名");
        AssertEqual("Max Wait", MacroField.Max, "英文 Max 字段名");
        AssertEqual("Next ID", MacroField.Next, "英文 Next 字段名");

        var zero = MacroPlanner.Build(new[]
        {
            R(1, "0", "", "", "", ""),
            R(2, "", "", "", "", ""),
        });
        Assert(!zero.IsValid && zero.Errors.Count == 1, "英文模式仅有编号 0/空白行应失败");
        AssertEqual(
            "ID: No executable steps: enter at least one non-blank command (command IDs may be 0 or higher)",
            zero.Errors[0].Display,
            "英文全局校验提示");

        var dup = MacroPlanner.Build(new[]
        {
            R(1, "1", "echo a", next: "2"),
            R(2, "2", "echo first", next: "-1"),
            R(3, "2", "echo second", next: "-1"),
        });
        Assert(dup.IsValid, "英文重复编号应允许执行：" + string.Join(" | ", dup.Errors.Select(e => e.Display)));
        AssertSequenceEqual(new[] { 1, 2 }, dup.Plan!.Steps.Select(s => s.Id), "英文重复编号只执行一次");
        AssertEqual("echo first", dup.Plan!.Steps[1].Command, "英文重复编号执行最上面一行");
        AssertSequenceEqual(new[] { 3 }, dup.Plan!.UnreferencedRowNumbers, "英文重复编号跳过行计为未执行");

        var rowErr = MacroPlanner.Build(new[]
        {
            R(1, "1", "", "abc", "-1", "-2"),
        });
        Assert(!rowErr.IsValid, "英文逐项校验失败");
        Assert(rowErr.Errors.Any(e => e.Display.Contains("Row 1 · Command String: Cannot be blank")), "英文命令空白提示：" + string.Join(" | ", rowErr.Errors.Select(e => e.Display)));
        Assert(rowErr.Errors.Any(e => e.Display.Contains("Row 1 · Min Wait: Min wait must be an integer (currently \"abc\")")), "英文最小等待整数提示");
        Assert(rowErr.Errors.Any(e => e.Display.Contains("Row 1 · Max Wait: Max wait cannot be less than 0 (currently -1)")), "英文最大等待负数提示");
        Assert(rowErr.Errors.Any(e => e.Display.Contains("Row 1 · Next ID: Must be -1 (end) or an ID of at least 0 (currently -2)")), "英文 next=-2 提示");

        var zeroMissing = MacroPlanner.Build(new[] { R(1, "1", "echo one", next: "0") });
        Assert(!zeroMissing.IsValid, "英文模式下没有编号 0 步骤时显式 next=0 应报错");
        Assert(zeroMissing.Errors.Any(e => e.Display.Contains("Row 1 · Next ID: ID 0 does not exist, and there is no available ID greater than 1 to continue")), "英文 next=0 缺失提示：" + string.Join(" | ", zeroMissing.Errors.Select(e => e.Display)));

        var maxBlankInvalid = MacroPlanner.Build(new[] { R(1, "1", "echo A", "1500", "", "-1") });
        Assert(!maxBlankInvalid.IsValid && maxBlankInvalid.Errors.Single().Message == "Max wait (1000) cannot be less than min wait (1500)", "英文空白最大等待比较提示：" + maxBlankInvalid.Errors.Single().Message);

        var missing = MacroPlanner.Build(new[] { R(1, "1", "echo A", "0", "0", "9") });
        Assert(!missing.IsValid && missing.Errors.Single().Message.Contains("ID 9 does not exist, and there is no available ID greater than 1 to continue"), "英文缺失编号回落失败提示：" + missing.Errors.Single().Message);
    }
    finally
    {
        UiText.Language = UiLanguage.Chinese;
    }

    Assert(!UiText.IsEnglish, "切回中文 IsEnglish 应为 false");
    AssertEqual("编号", MacroField.Id, "中文 ID 字段名恢复");
    var zh = MacroPlanner.Build(new[]
    {
        R(1, "0", "", "", "", ""),
        R(2, "", "", "", "", ""),
    });
    AssertEqual("编号：没有可执行的步骤：请至少填写一条非空命令（命令编号可为 0 或更大）", zh.Errors.Single().Display, "切回中文校验提示恢复");
});

AddSync("38 中英文切换：txt 表头随语言切换，导入兼容中英文表头，解析错误随语言", () =>
{
    var rows = new[] { R(1, "1", "echo ok", "", "", "-1") };
    try
    {
        UiText.Language = UiLanguage.English;
        string englishText = MacroScriptFile.Serialize(rows);
        Assert(
            englishText.StartsWith("ID,Command String,Min Wait(ms),Max Wait(ms),Next ID\r\n", StringComparison.Ordinal),
            "英文模式导出英文表头：" + englishText.Split("\r\n")[0]);
        AssertEqual(MacroScriptFile.EnglishHeader, MacroScriptFile.Header, "英文 Header 属性");
        Assert(MacroScriptFile.Parse(englishText).IsSuccess, "英文表头导出文件可解析");
        Assert(MacroScriptFile.Parse(MacroScriptFile.ChineseHeader + "\r\n1,echo ok,,,-1\r\n").IsSuccess, "英文模式下仍兼容中文表头");
        Assert(MacroScriptFile.Parse("ID , Command String , Min Wait （ms） , Max Wait(ms) , Next ID\r\n1,echo ok,,,-1\r\n").IsSuccess, "英文表头容忍空格与全角括号");

        var empty = MacroScriptFile.Parse("");
        Assert(!empty.IsSuccess && empty.Errors.Single() == "The file is empty", "英文空文件错误：" + string.Join(" | ", empty.Errors));
        var noRows = MacroScriptFile.Parse(MacroScriptFile.EnglishHeader + "\r\n");
        Assert(!noRows.IsSuccess && noRows.Errors.Single() == "The file contains no macro steps", "英文只有表头错误：" + string.Join(" | ", noRows.Errors));
        var badCols = MacroScriptFile.Parse(MacroScriptFile.EnglishHeader + "\r\n1,echo a,100,100\r\n");
        Assert(
            !badCols.IsSuccess && badCols.Errors.Single().Contains("Line 2: incorrect column count (expected 5 columns, got 4)"),
            "英文列数错误提示：" + string.Join(" | ", badCols.Errors));
        var badHeader = MacroScriptFile.Parse("id,command\r\n1,echo a\r\n");
        Assert(
            !badHeader.IsSuccess && badHeader.Errors.Single().Contains("Line 1: missing or unrecognized header") && badHeader.Errors.Single().Contains(MacroScriptFile.EnglishHeader),
            "英文表头错误提示：" + string.Join(" | ", badHeader.Errors));
        var badQuotes = MacroScriptFile.Parse(MacroScriptFile.EnglishHeader + "\r\n1,\"echo 未闭合,100,100,-1\r\n");
        Assert(!badQuotes.IsSuccess && badQuotes.Errors.Single().Contains("Unterminated double quote"), "英文引号错误提示：" + string.Join(" | ", badQuotes.Errors));

        var newLineError = AssertThrows<InvalidOperationException>(
            () => MacroScriptFile.Serialize(new[] { R(1, "1", "echo a\necho b", "100", "100", "-1") }),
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
        MacroScriptFile.Serialize(rows).StartsWith("编号,命令字符串,最小等待(ms),最大等待(ms),下一个编号\r\n", StringComparison.Ordinal),
        "切回中文导出中文表头");
    Assert(MacroScriptFile.Parse("ID,Command String,Min Wait(ms),Max Wait(ms),Next ID\r\n1,echo ok,,,-1\r\n").IsSuccess, "中文模式下兼容英文表头");
    var zhBadCols = MacroScriptFile.Parse(MacroScriptFile.ChineseHeader + "\r\n1,echo a,100,100\r\n");
    Assert(
        !zhBadCols.IsSuccess && zhBadCols.Errors.Single().Contains("第 2 行：列数不正确（应为 5 列，实际为 4 列）"),
        "切回中文解析错误恢复：" + string.Join(" | ", zhBadCols.Errors));
});

if (OperatingSystem.IsWindows())
{
    Add("39 中英文切换：CmdSession 退出提示与异常随当前语言切换（真实 cmd）", async () =>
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

AddSync("40 空白/纯空格编号按编号 0 处理：命令非空则作为编号 0 步骤按顺序执行，命令空白为占位行；txt 原样保留并可导入执行", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "", "", "", "", ""),                          // 空白编号 + 空白命令：占位行
        R(2, "   ", "echo first", "", "", ""),             // 空白编号 + 命令：编号 0 第 1 步
        R(3, "0", "echo second", "100", "200", "abc"),     // 编号 0 第 2 步：下一个编号列被忽略
        R(4, "1", "echo one", "", "", ""),
        R(5, "1", "echo one duplicate", "", "", ""),
        R(6, "2", "echo two", "", "", ""),
    });
    Assert(result.IsValid, "空白编号与重复正编号组合应有效：" + string.Join(" | ", result.Errors.Select(e => e.Display)));
    var plan = result.Plan!;
    Assert(!plan.IsLooping, "空白编号步骤按顺序执行，不形成循环");
    AssertSequenceEqual(new[] { 0, 0, 1, 2 }, plan.Steps.Select(s => s.Id), "空白编号按 0 顺序执行，再接正编号 1、2");
    AssertSequenceEqual(new[] { 2, 3, 4, 6 }, plan.Steps.Select(s => s.RowNumber), "按表格顺序执行编号 0 步骤，再接正编号步骤");
    AssertSequenceEqual(new[] { "echo first", "echo second", "echo one", "echo two" }, plan.Steps.Select(s => s.Command), "执行命令");
    AssertSequenceEqual(new[] { 0, 1, 2, 3 }, plan.Steps.Select(s => s.NextId), "编号 0 步骤内部串联，最后接正编号起点");
    AssertSequenceEqual(new[] { 0, 1, 2, -1 }, plan.Steps.Select(s => s.ResolvedNextId), "解析后的后继编号");
    AssertSequenceEqual(new[] { 1, 2, 3, -1 }, plan.Steps.Select(s => s.NextStepIndex), "后继步骤下标");
    Assert(!plan.Steps[0].IsLast && !plan.Steps[1].IsLast && !plan.Steps[2].IsLast && plan.Steps[3].IsLast, "只有最后一步 IsLast");
    AssertEqual(1000, plan.Steps[0].MinMs, "编号 0 步骤空白最小等待按 1000");
    AssertEqual(100, plan.Steps[1].MinMs, "编号 0 步骤显式最小等待生效");
    AssertSequenceEqual(new[] { 1, 5 }, plan.UnreferencedRowNumbers, "空白命令占位行与重复正编号行均计为未执行");

    var rows = new[]
    {
        R(1, "", "", "", "", ""),
        R(2, "", "echo blank", "", "", ""),
        R(3, "1", "echo one", "", "", "-1"),
    };
    string text = MacroScriptFile.Serialize(rows);
    AssertEqual(",,,,", text.Split("\r\n")[1], "空白编号占位行导出时字段保持空白");
    AssertEqual(",echo blank,,,", text.Split("\r\n")[2], "空白编号命令行导出时编号字段保持空白");
    var parsed = MacroScriptFile.Parse(text);
    Assert(parsed.IsSuccess && parsed.Rows[1].Id == "" && parsed.Rows[1].Command == "echo blank", "空白编号可原样导入");
    var parsedPlan = MacroPlanner.Build(parsed.Rows);
    Assert(parsedPlan.IsValid, "导入后空白编号命令行按编号 0 执行：" + string.Join(" | ", parsedPlan.Errors.Select(e => e.Display)));
    AssertSequenceEqual(new[] { "echo blank", "echo one" }, parsedPlan.Plan!.Steps.Select(s => s.Command), "导入后空白编号命令行作为编号 0 步骤先执行");
    AssertSequenceEqual(new[] { 0, 1 }, parsedPlan.Plan!.Steps.Select(s => s.Id), "导入后执行编号序列");
    AssertSequenceEqual(new[] { 1 }, parsedPlan.Plan!.UnreferencedRowNumbers, "导入后空白命令占位行未执行");
});

AddSync("41 用户示例 1.txt：11 行编号 0 按表格顺序执行 4 条非空命令，空白占位行跳过，忽略下一个编号", () =>
{
    var rows = new[]
    {
        R(1, "0", "dir /p", "1000", "1500", "2"),
        R(2, "0", "", "", "", ""),
        R(3, "0", "help", "500", "1500", "1"),
        R(4, "0", "cls", "100", "500", "3"),
        R(5, "0", "", "", "", ""),
        R(6, "0", "", "", "", ""),
        R(7, "0", "", "", "", ""),
        R(8, "0", "date /t", "600", "1000", "4"),
        R(9, "0", "", "", "", ""),
        R(10, "0", "", "", "", ""),
        R(11, "0", "", "", "", ""),
    };

    var result = MacroPlanner.Build(rows);
    Assert(result.IsValid, "1.txt 应可直接运行：" + string.Join(" | ", result.Errors.Select(e => e.Display)));
    var plan = result.Plan!;
    Assert(!plan.IsLooping, "1.txt 按顺序执行，不形成循环");
    AssertSequenceEqual(new[] { 0, 0, 0, 0 }, plan.Steps.Select(s => s.Id), "执行编号序列");
    AssertSequenceEqual(new[] { 1, 3, 4, 8 }, plan.Steps.Select(s => s.RowNumber), "按表格顺序执行 4 条非空命令");
    AssertSequenceEqual(new[] { "dir /p", "help", "cls", "date /t" }, plan.Steps.Select(s => s.Command), "执行命令顺序");
    AssertSequenceEqual(new[] { 1000, 500, 100, 600 }, plan.Steps.Select(s => s.MinMs), "最小等待");
    AssertSequenceEqual(new[] { 1500, 1500, 500, 1000 }, plan.Steps.Select(s => s.MaxMs), "最大等待");
    AssertSequenceEqual(new[] { 1, 2, 3, -1 }, plan.Steps.Select(s => s.NextStepIndex), "按表格顺序串联后继步骤下标");
    Assert(plan.Steps.Take(3).All(s => !s.IsLast) && plan.Steps[3].IsLast, "只有最后一步 IsLast");
    AssertSequenceEqual(new[] { 2, 5, 6, 7, 9, 10, 11 }, plan.UnreferencedRowNumbers, "7 行空白命令占位行未执行");
});

Add("42 Runner 依次执行多个编号 0 步骤并接正编号步骤；下一个编号 0 回跳循环", async () =>
{
    var plan = MacroPlanner.Build(new[]
    {
        R(1, "0", "echo Z1", "10", "10", "2"),
        R(2, "0", "", "", "", ""),
        R(3, "0", "echo Z2", "20", "20", "1"),
        R(4, "1", "echo P1", "30", "30", "-1"),
    }).Plan!;
    Assert(!plan.IsLooping && plan.Steps.Count == 3, "应生成 0 → 0 → 1 共 3 步的非循环计划");

    var log = new List<string>();
    var executedRowNumbers = new List<int>();
    await MacroRunner.RunAsync(
        plan,
        (command, _) => { log.Add("exec:" + command); return Task.CompletedTask; },
        (ms, _) => { log.Add("wait:" + ms); return Task.CompletedTask; },
        p =>
        {
            if (p.Phase == MacroPhase.Executing)
            {
                executedRowNumbers.Add(p.Step.RowNumber);
            }
        },
        default,
        new Random(3));

    AssertSequenceEqual(
        new[] { "exec:echo Z1", "wait:10", "exec:echo Z2", "wait:20", "exec:echo P1", "wait:30" },
        log,
        "多个编号 0 步骤按表格顺序依次执行后再执行正编号步骤");
    AssertSequenceEqual(new[] { 1, 3, 4 }, executedRowNumbers, "进度指向各自正确的表格行");

    // 编号 0 步骤（忽略下一个编号 -1）→ 正编号 1（下一个编号 0 回跳到第一条编号 0 步骤）→ 循环直到取消。
    var loopPlan = MacroPlanner.Build(new[]
    {
        R(1, "0", "echo Z", "0", "0", "-1"),
        R(2, "1", "echo P", "0", "0", "0"),
    }).Plan!;
    Assert(loopPlan.IsLooping, "编号 1 的下一个编号 0 应形成循环计划");

    using var cts = new CancellationTokenSource();
    var loopLog = new List<string>();
    int executions = 0;
    await AssertThrowsAsync<OperationCanceledException>(() => MacroRunner.RunAsync(
        loopPlan,
        (command, _) =>
        {
            executions++;
            loopLog.Add("exec:" + command);
            if (executions == 5)
            {
                cts.Cancel();
            }

            return Task.CompletedTask;
        },
        (ms, _) => { loopLog.Add("wait:" + ms); return Task.CompletedTask; },
        cancellationToken: cts.Token,
        random: new Random(5)), "编号 0 ↔ 编号 1 循环执行取消");

    AssertSequenceEqual(
        new[] { "exec:echo Z", "wait:0", "exec:echo P", "wait:0", "exec:echo Z", "wait:0", "exec:echo P", "wait:0", "exec:echo Z" },
        loopLog,
        "循环按 0 → 1 → 0 反复执行（编号 0 的 -1 被忽略，编号 1 的 0 回跳）");
});

AddSync("43 编号 0 行：命令非空时校验等待且忽略下一个编号；命令空白占位行不校验任何字段", () =>
{
    var invalid = MacroPlanner.Build(new[]
    {
        R(1, "0", "echo zero", "500", "100", "abc"),
        R(2, "0", "", "bad", "bad", "bad"),
    });
    Assert(!invalid.IsValid, "编号 0 非空命令等待非法应报错");
    AssertEqual(1, invalid.Errors.Count, "只报第 1 行最大等待<最小等待；不校验被忽略的下一个编号与占位行");
    Assert(invalid.Errors[0].RowNumber == 1 && invalid.Errors[0].Field == MacroField.Max && invalid.Errors[0].Message.Contains("不能小于"), "错误定位第 1 行最大等待：" + invalid.Errors[0].Display);

    var valid = MacroPlanner.Build(new[]
    {
        R(1, "0", "echo zero", "10", "20", "abc"),
        R(2, "0", "", "bad", "bad", "bad"),
    });
    Assert(valid.IsValid, "编号 0 行的下一个编号内容被忽略，空白占位行不校验：" + string.Join(" | ", valid.Errors.Select(e => e.Display)));
    var step = valid.Plan!.Steps.Single();
    AssertEqual(0, step.Id, "执行步骤编号为 0");
    AssertEqual(10, step.MinMs, "最小等待");
    AssertEqual(20, step.MaxMs, "最大等待");
    AssertEqual(-1, step.NextId, "唯一编号 0 步骤没有后继编号");
    AssertEqual(-1, step.ResolvedNextId, "唯一编号 0 步骤解析为结束");
    AssertEqual(-1, step.NextStepIndex, "唯一编号 0 步骤无后继步骤");
    Assert(step.IsLast, "唯一编号 0 步骤为最后一步");
    AssertSequenceEqual(new[] { 2 }, valid.Plan!.UnreferencedRowNumbers, "编号 0 空白命令占位行未引用");
});

AddSync("44 串口命令解析：SERIAL_HEX_ 十六进制字节与 SERIAL_ASCII_ 字符串，非法十六进制/奇数位/空负载报错", () =>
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

AddSync("45 串口号规范化：COM3/com3/COM03/3 → COM3，空白/格式错误/越界报错；默认 115200 8N1", () =>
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

AddSync("46 执行计划串口预检：校验计划内 SERIAL_HEX_ 十六进制并收集合法 HEX/ASCII 步骤，未引用行不检查", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "0", "SERIAL_HEX_01AD4F3E", "10", "20", "99"),
        R(2, "0", "SERIAL_HEX_09DJ", "10", "20", "abc"),
        R(3, "0", "SERIAL_ASCII_HELLO,WORLD", "10", "20", "-1"),
        R(4, "1", "echo OK", "0", "0", "-1"),
        R(5, "9", "SERIAL_HEX_ZZ", "bad", "bad", "bad"),
    });
    Assert(result.IsValid && result.Plan is not null, "含串口命令的计划应由规划器正常通过（串口负载由预检负责）：" + string.Join(" | ", result.Errors.Select(e => e.Display)));

    SerialPlanCheck check = SerialPlanInspector.Inspect(result.Plan!);
    Assert(check.UsesSerial, "应识别为使用了串口");
    AssertEqual(2, check.Commands.Count, "合法串口步骤数（第 1 行 HEX、第 3 行 ASCII）");
    AssertEqual(1, check.Errors.Count, "非法串口命令数（仅第 2 行 SERIAL_HEX_09DJ）");
    ValidationIssue issue = check.Errors[0];
    Assert(issue.RowNumber == 2 && issue.Field == MacroField.Command, "串口语法错误定位第 2 行命令字符串：" + issue.Display);
    Assert(issue.Message.Contains("09DJ") && issue.Message.Contains("不是有效的十六进制"), "错误说明非法十六进制：" + issue.Message);

    AssertEqual(0, check.Commands[0].StepIndex, "第 1 行 HEX 步骤下标");
    AssertEqual(1, check.Commands[0].RowNumber, "第 1 行 HEX 行号");
    AssertEqual(SerialPayloadKind.Hex, check.Commands[0].Command.Kind, "第 1 行负载类型");
    AssertSequenceEqual(new byte[] { 0x01, 0xAD, 0x4F, 0x3E }, check.Commands[0].Command.Bytes, "第 1 行十六进制字节");

    AssertEqual(2, check.Commands[1].StepIndex, "第 3 行 ASCII 步骤下标（中间包含非法行）");
    AssertEqual(3, check.Commands[1].RowNumber, "第 3 行 ASCII 行号");
    AssertEqual(SerialPayloadKind.Ascii, check.Commands[1].Command.Kind, "第 3 行负载类型");
    AssertEqual("HELLO,WORLD", check.Commands[1].Command.Payload, "第 3 行 ASCII 文本");

    var plain = MacroPlanner.Build(new[] { R(1, "1", "echo plain", "0", "0", "-1") });
    SerialPlanCheck plainCheck = SerialPlanInspector.Inspect(plain.Plan!);
    Assert(!plainCheck.UsesSerial, "纯 cmd 计划不使用串口");
    AssertEqual(0, plainCheck.Commands.Count, "纯 cmd 计划无串口步骤");
    AssertEqual(0, plainCheck.Errors.Count, "纯 cmd 计划无串口错误");
});

AddSync("47 串口打开失败报错（中英文）：不存在的串口抛出 SerialPortOpenException 并指出串口号；非法参数直接报错", () =>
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
        Assert(!SerialPortSettings.TryNormalizePortName("", out _, out string? enPortErr) && enPortErr is not null && enPortErr.Contains("Cannot be blank"), "英文空串口号提示：" + enPortErr);
    }
    finally
    {
        UiText.Language = previous;
    }
});

AddSync("48 命令编号 -1 表示跳过：不执行、不校验任何字段并计入未引用行；全部为 -1 报没有可执行步骤；英文提示", () =>
{
    var result = MacroPlanner.Build(new[]
    {
        R(1, "0", "echo ZERO", "0", "0", "bad-next"),
        R(2, "-1", "", "bad", "bad", "bad"),
        R(3, "-1", "SERIAL_HEX_09DJ", "-5", "-10", "1"),
        R(4, "1", "echo ONE", "0", "0", "2"),
        R(5, "2", "echo TWO", "0", "0", "-1"),
        R(6, " -1 ", "echo SKIPPED-WITH-SPACES"),
    });
    Assert(result.IsValid && result.Plan is not null, "-1 行不校验且不阻塞执行计划：" + string.Join(" | ", result.Errors.Select(e => e.Display)));
    AssertSequenceEqual(new[] { 0, 1, 2 }, result.Plan!.Steps.Select(s => s.Id), "执行步骤仅含编号 0、1、2（-1 行被跳过）");
    AssertSequenceEqual(new[] { "echo ZERO", "echo ONE", "echo TWO" }, result.Plan.Steps.Select(s => s.Command), "执行命令不含 -1 行");
    AssertSequenceEqual(new[] { 2, 3, 6 }, result.Plan.UnreferencedRowNumbers, "-1 行（含带首尾空白的 -1）均列为未引用行");
    Assert(!result.Plan.IsLooping, "非循环计划");

    // -1 行不参与串口预检：计划内没有串口步骤，即使 -1 行含非法 SERIAL_HEX_09DJ 也不报错。
    SerialPlanCheck check = SerialPlanInspector.Inspect(result.Plan);
    Assert(!check.UsesSerial && check.Errors.Count == 0, "-1 行内的 SERIAL_HEX_09DJ 不参与串口预检");

    // 全部为 -1 行：没有可执行步骤，且不校验 -1 行的命令/等待/下一个编号。
    var skipOnly = MacroPlanner.Build(new[]
    {
        R(1, "-1", "echo skipped", "bad", "bad", "bad"),
        R(2, "-1", "", "", "", ""),
    });
    Assert(!skipOnly.IsValid && skipOnly.Errors.Count == 1 && skipOnly.Errors[0].Field == MacroField.Id && skipOnly.Errors[0].RowNumber is null, "全部为 -1 行时提示没有可执行步骤");
    Assert(skipOnly.Errors[0].Message.Contains("没有可执行的步骤"), "全部 -1 行的错误信息：" + skipOnly.Errors[0].Message);

    // -1 行不影响正编号起点/缺失编号回落规则。
    var fallback = MacroPlanner.Build(new[]
    {
        R(1, "-1", "echo skipped"),
        R(2, "2", "echo B", "0", "0", "-1"),
        R(3, "-1", "SERIAL_HEX_", "x", "y", "z"),
    });
    Assert(fallback.IsValid && fallback.Plan is not null, "-1 行不影响正编号起点：" + string.Join(" | ", fallback.Errors.Select(e => e.Display)));
    AssertSequenceEqual(new[] { 2 }, fallback.Plan!.Steps.Select(s => s.Id), "从最小可用正编号 2 开始");
    AssertSequenceEqual(new[] { 1, 3 }, fallback.Plan.UnreferencedRowNumbers, "两行 -1 均未引用");

    // 英文提示：-1 跳过不报错，小于 -1 报英文错误。
    UiLanguage previous = UiText.Language;
    try
    {
        UiText.Language = UiLanguage.English;
        var en = MacroPlanner.Build(new[]
        {
            R(1, "-1", "echo skipped", "bad", "bad", "bad"),
            R(2, "-2", "echo bad"),
        });
        Assert(!en.IsValid && en.Errors.Count == 1 && en.Errors[0].RowNumber == 2, "英文模式 -1 跳过且只报 -2 行");
        Assert(
            en.Errors[0].Message.Contains("ID must be greater than or equal to -1")
            && en.Errors[0].Message.Contains("-1 skips the row")
            && en.Errors[0].Message.Contains("-2"),
            "英文小于 -1 的提示：" + en.Errors[0].Message);
    }
    finally
    {
        UiText.Language = previous;
    }
});

AddSync("49 终端日志文件：按本地时间 年-月-日-小时-分钟-秒钟.log 命名，UTF-8 BOM + 追加原样文本（含 SERIAL_HEX_ 串口命令原文）、即时刷新、同秒复用追加", () =>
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
            // 未关闭时即可读取（自动刷新），换行与内容原样保存（含串口步骤的原始命令行），空文本被忽略。
            byte[] bytes = ReadBytesShared(log.FilePath);
            Assert(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, "日志文件为带 BOM 的 UTF-8");
            AssertEqual("第一行 > echo 你好\r\n你好\r\nSERIAL_HEX_089ABC\n", ReadLogShared(log.FilePath), "未关闭时即可读取（自动刷新），写入内容原样保存（含 SERIAL_HEX_ 原文，空文本忽略）");
        }

        // 同一秒再次开启记录：复用同一文件名并追加写入，不覆盖旧内容、不重复写入 BOM。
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
