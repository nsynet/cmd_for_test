using System.Globalization;
using System.Text;

namespace CmdForTest.Core;

/// <summary>导入 txt 宏脚本的解析结果。</summary>
public sealed record MacroScriptParseResult(
    bool IsSuccess,
    IReadOnlyList<MacroRowData> Rows,
    IReadOnlyList<string> Errors)
{
    public static MacroScriptParseResult Ok(IReadOnlyList<MacroRowData> rows) =>
        new(true, rows, Array.Empty<string>());

    public static MacroScriptParseResult Fail(IReadOnlyList<string> errors) =>
        new(false, Array.Empty<MacroRowData>(), errors);
}

/// <summary>
/// 宏脚本 txt 文件的读写。
///
/// 文本格式（UTF-8，每行一条记录，行尾使用 CRLF）：
///   首行固定为表头：命令字符串,最小等待(ms),最大等待(ms),跳转关键字
///   之后每行是一条宏步骤，共 4 列，依次对应界面表格的命令字符串、最小等待、最大等待与跳转关键字列
///   （运行时只读的“实际延时值”不导出）。
///   字段中如包含逗号、双引号、首尾空白，按 CSV 规则用双引号包裹，字段内的双引号写成两个双引号。
///
/// 导出保留表格里的原始文本（包括空白或暂未填好的值）；导入只检查文件结构是否合法，
/// 各步骤是否满足执行条件仍由点击 Run 时的 MacroPlanner 校验。
/// </summary>
public static class MacroScriptFile
{
    public const string ChineseHeader = "命令字符串,最小等待(ms),最大等待(ms),跳转关键字";
    public const string EnglishHeader = "Command String,Min Wait(ms),Max Wait(ms),Jump Keyword";
    public const int MaxRows = 5000;
    public const long MaxFileBytes = 2 * 1024 * 1024;

    /// <summary>当前语言下的导出表头（中文 / 英文）；导入时中英文表头及带“命令执行后的”前缀的旧版 4 列中文表头都接受。</summary>
    public static string Header => UiText.Pick(ChineseHeader, EnglishHeader);

    private static readonly string[][] AcceptedHeaders =
    {
        new[] { "命令字符串", "最小等待(ms)", "最大等待(ms)", "跳转关键字" },
        new[] { "命令字符串", "命令执行后的最小等待(ms)", "命令执行后的最大等待(ms)", "跳转关键字" },
        new[] { "Command String", "Min Wait(ms)", "Max Wait(ms)", "Jump Keyword" },
    };

    private static string T(string chinese, string english) => UiText.Pick(chinese, english);

    public static string Serialize(IReadOnlyList<MacroRowData> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);

        var builder = new StringBuilder();
        builder.Append(Header).Append("\r\n");
        foreach (MacroRowData row in rows)
        {
            EnsureNoNewLine(row);
            builder.Append(EscapeField(row.Command)).Append(',')
                .Append(EscapeField(row.Min)).Append(',')
                .Append(EscapeField(row.Max)).Append(',')
                .Append(EscapeField(row.Keyword)).Append("\r\n");
        }

        return builder.ToString();
    }

    public static MacroScriptParseResult Parse(string? text)
    {
        text ??= string.Empty;
        if (text.Length > 0 && text[0] == '\uFEFF')
        {
            text = text[1..];
        }

        string normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        string[] lines = normalized.Split('\n');

        var errors = new List<string>();
        var rows = new List<MacroRowData>();
        bool headerSeen = false;

        for (int lineIndex = 0; lineIndex < lines.Length; lineIndex++)
        {
            string line = lines[lineIndex];
            if (line.Trim().Length == 0)
            {
                continue;
            }

            int lineNumber = lineIndex + 1;

            if (!headerSeen)
            {
                headerSeen = true;
                if (!TryParseRecord(line, out List<string> header, out string? headerError))
                {
                    errors.Add(T($"第 {lineNumber} 行：表头格式有误（{headerError}）", $"Line {lineNumber}: invalid header format ({headerError})"));
                    return MacroScriptParseResult.Fail(errors);
                }

                if (header.Count != AcceptedHeaders[0].Length || !HeaderMatches(header))
                {
                    errors.Add(T(
                        $"第 {lineNumber} 行：缺少或无法识别表头；首行应为：{Header}",
                        $"Line {lineNumber}: missing or unrecognized header; the first line should be: {Header}"));
                    return MacroScriptParseResult.Fail(errors);
                }

                continue;
            }

            if (!TryParseRecord(line, out List<string> fields, out string? error))
            {
                errors.Add(T($"第 {lineNumber} 行：{error}", $"Line {lineNumber}: {error}"));
                continue;
            }

            if (fields.Count != 4)
            {
                errors.Add(T(
                    $"第 {lineNumber} 行：列数不正确（应为 4 列，实际为 {fields.Count} 列）",
                    $"Line {lineNumber}: incorrect column count (expected 4 columns, got {fields.Count})"));
                continue;
            }

            if (rows.Count >= MaxRows)
            {
                errors.Add(T(
                    $"第 {lineNumber} 行：步骤数量超过上限，最多支持 {MaxRows} 条",
                    $"Line {lineNumber}: too many steps; the maximum is {MaxRows}"));
                break;
            }

            rows.Add(new MacroRowData
            {
                RowNumber = rows.Count + 1,
                Command = fields[0],
                Min = fields[1],
                Max = fields[2],
                Keyword = fields[3],
            });
        }

        if (!headerSeen)
        {
            errors.Add(T("文件内容为空", "The file is empty"));
            return MacroScriptParseResult.Fail(errors);
        }

        if (errors.Count > 0)
        {
            return MacroScriptParseResult.Fail(errors);
        }

        if (rows.Count == 0)
        {
            errors.Add(T("文件中没有宏步骤", "The file contains no macro steps"));
            return MacroScriptParseResult.Fail(errors);
        }

        return MacroScriptParseResult.Ok(rows);
    }

    /// <summary>把宏步骤写成带 UTF-8 BOM 的 txt 文件，方便 Windows 记事本等工具正确识别中文。</summary>
    public static void Write(string path, IReadOnlyList<MacroRowData> rows)
    {
        string text = Serialize(rows);
        File.WriteAllText(path, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }

    /// <summary>
    /// 读取 txt 宏脚本：支持 UTF-8（含/不含 BOM）、UTF-16（带 BOM）；非 UTF-8 字节按系统 ANSI 代码页回退解码。
    /// </summary>
    public static string Read(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            throw new FileNotFoundException(T("找不到宏脚本文件", "Macro script file not found"), path);
        }

        if (info.Length > MaxFileBytes)
        {
            throw new InvalidDataException(T(
                $"脚本文件过大（{info.Length} 字节），最大支持 {MaxFileBytes} 字节",
                $"Script file is too large ({info.Length} bytes); maximum supported size is {MaxFileBytes} bytes"));
        }

        byte[] bytes = File.ReadAllBytes(path);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }

        try
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            int codePage = CultureInfo.CurrentCulture.TextInfo.ANSICodePage;
            if (codePage <= 0)
            {
                codePage = 936;
            }

            return Encoding.GetEncoding(codePage).GetString(bytes);
        }
    }

    private static bool HeaderMatches(IReadOnlyList<string> header)
    {
        foreach (string[] expected in AcceptedHeaders)
        {
            if (header.Count != expected.Length)
            {
                continue;
            }

            bool matched = true;
            for (int i = 0; i < expected.Length; i++)
            {
                if (!string.Equals(
                        NormalizeHeaderField(header[i]),
                        NormalizeHeaderField(expected[i]),
                        StringComparison.Ordinal))
                {
                    matched = false;
                    break;
                }
            }

            if (matched)
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeHeaderField(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (char ch in value)
        {
            if (char.IsWhiteSpace(ch))
            {
                continue;
            }

            builder.Append(ch switch
            {
                '（' => '(',
                '）' => ')',
                _ => ch,
            });
        }

        return builder.ToString();
    }

    /// <summary>
    /// 解析单行 CSV 记录：
    ///  - 未加引号的字段去除首尾空格；
    ///  - 以双引号开头的字段原样保留内部内容，支持逗号、双引号和首尾空白，字段内的双引号写作两个双引号；
    ///  - 字段之间用逗号分隔，允许空字段（如连续的逗号）。
    /// </summary>
    private static bool TryParseRecord(string line, out List<string> fields, out string? error)
    {
        fields = new List<string>();
        error = null;

        int i = 0;
        int length = line.Length;

        while (true)
        {
            while (i < length && (line[i] == ' ' || line[i] == '\t'))
            {
                i++;
            }

            if (i < length && line[i] == '"')
            {
                i++;
                var builder = new StringBuilder();
                bool closed = false;

                while (i < length)
                {
                    char ch = line[i];
                    if (ch == '"')
                    {
                        if (i + 1 < length && line[i + 1] == '"')
                        {
                            builder.Append('"');
                            i += 2;
                            continue;
                        }

                        closed = true;
                        i++;
                        break;
                    }

                    builder.Append(ch);
                    i++;
                }

                if (!closed)
                {
                    error = T("双引号未闭合", "Unterminated double quote");
                    return false;
                }

                fields.Add(builder.ToString());

                while (i < length && (line[i] == ' ' || line[i] == '\t'))
                {
                    i++;
                }

                if (i == length)
                {
                    return true;
                }

                if (line[i] != ',')
                {
                    error = T(
                        $"双引号结束后存在多余字符“{line[i]}”",
                        $"Unexpected character after closing double quote: \"{line[i]}\"");
                    return false;
                }

                i++; // 跳过逗号，继续解析下一个字段（即使后面为空字段）
            }
            else
            {
                int start = i;
                while (i < length && line[i] != ',')
                {
                    if (line[i] == '"')
                    {
                        error = T("未用双引号包裹的字段中出现双引号", "A double quote appears inside an unquoted field");
                        return false;
                    }

                    i++;
                }

                fields.Add(line[start..i].Trim());

                if (i == length)
                {
                    return true;
                }

                i++; // 跳过逗号
            }
        }
    }

    private static string EscapeField(string? value)
    {
        string text = value ?? string.Empty;
        if (text.Length == 0)
        {
            return string.Empty;
        }

        bool needsQuotes =
            text.Contains(',') ||
            text.Contains('"') ||
            char.IsWhiteSpace(text[0]) ||
            char.IsWhiteSpace(text[^1]);

        if (!needsQuotes)
        {
            return text;
        }

        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }

    private static void EnsureNoNewLine(MacroRowData row)
    {
        if (ContainsNewLine(row.Command) || ContainsNewLine(row.Min)
            || ContainsNewLine(row.Max) || ContainsNewLine(row.Keyword))
        {
            throw new InvalidOperationException(T(
                "宏步骤的字段中不能包含换行符，无法导出为 txt 宏脚本",
                "Macro step fields cannot contain line breaks and cannot be exported to a txt macro script"));
        }
    }

    private static bool ContainsNewLine(string? value) =>
        !string.IsNullOrEmpty(value) && value.IndexOfAny(new[] { '\r', '\n' }) >= 0;
}
