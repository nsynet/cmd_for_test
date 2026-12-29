using System.Globalization;
using System.Text;

namespace CmdForTest.Core;

/// <summary>串口命令的负载类型：十六进制字节或 ASCII 字符串。</summary>
public enum SerialPayloadKind
{
    Hex,
    Ascii,
}

/// <summary>
/// 解析后的串口发送命令。Payload 为实际发送的内容（ASCII 外层双引号仅作语法包裹，不包含在 Payload 中），
/// Bytes 为实际写入串口的字节。
/// </summary>
public sealed record SerialCommand(SerialPayloadKind Kind, string Payload, byte[] Bytes);

/// <summary>
/// 串口命令解析与校验：
///  - SERIAL_HEX_&lt;十六进制&gt;：非空、仅含 0-9/A-F（不区分大小写）、长度为偶数，每两个字符转换为一个字节；
///  - SERIAL_ASCII_&lt;文本&gt;：非空、仅含 ASCII 字符，按 ASCII 编码发送；文本含空格时必须用双引号包裹
///    （例如 SERIAL_ASCII_"analogRead A1"，外层双引号不会发送，字符串内的字面双引号写成两个双引号）。
/// 前缀不区分大小写；命令不是以这两个前缀开头时原样交给 cmd 执行。
/// </summary>
public static class SerialCommandParser
{
    public const string HexPrefix = "SERIAL_HEX_";
    public const string AsciiPrefix = "SERIAL_ASCII_";

    private static string T(string chinese, string english) => UiText.Pick(chinese, english);

    /// <summary>命令（忽略首尾空白后）是否以 SERIAL_HEX_ 或 SERIAL_ASCII_ 开头。</summary>
    public static bool HasSerialPrefix(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        string text = command.Trim();
        return text.StartsWith(HexPrefix, StringComparison.OrdinalIgnoreCase)
            || text.StartsWith(AsciiPrefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 解析命令：
    ///  - 返回 false 表示不是串口命令（serial 与 error 均为 null）；
    ///  - 返回 true 表示是串口命令：成功时 serial 非空，失败时 error 为当前语言的校验提示。
    /// </summary>
    public static bool TryParse(string? command, out SerialCommand? serial, out string? error)
    {
        serial = null;
        error = null;
        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        string text = command.Trim();
        if (text.StartsWith(HexPrefix, StringComparison.OrdinalIgnoreCase))
        {
            string payload = text[HexPrefix.Length..];
            if (payload.Length == 0)
            {
                error = T(
                    "SERIAL_HEX_ 后的十六进制数据不能为空",
                    "Hex data after SERIAL_HEX_ cannot be blank");
                return true;
            }

            foreach (char c in payload)
            {
                if (!char.IsAsciiHexDigit(c))
                {
                    error = T(
                        $"SERIAL_HEX_ 后的“{Shorten(payload)}”不是有效的十六进制数据（只能包含 0-9、A-F，不区分大小写）",
                        $"Hex data after SERIAL_HEX_ (\"{Shorten(payload)}\") is not valid hex (use only 0-9 and A-F, case-insensitive)");
                    return true;
                }
            }

            if (payload.Length % 2 != 0)
            {
                error = T(
                    $"SERIAL_HEX_ 后的十六进制数据长度必须为偶数（当前为 {payload.Length} 位）",
                    $"Hex data after SERIAL_HEX_ must have an even number of digits (currently {payload.Length})");
                return true;
            }

            var bytes = new byte[payload.Length / 2];
            for (int i = 0; i < bytes.Length; i++)
            {
                bytes[i] = byte.Parse(payload.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            }

            serial = new SerialCommand(SerialPayloadKind.Hex, payload, bytes);
            return true;
        }

        if (text.StartsWith(AsciiPrefix, StringComparison.OrdinalIgnoreCase))
        {
            string raw = text[AsciiPrefix.Length..];
            string payload;
            if (raw.Length > 0 && raw[0] == '"')
            {
                var builder = new StringBuilder(raw.Length);
                bool closed = false;
                int i = 1;
                while (i < raw.Length)
                {
                    char c = raw[i];
                    if (c == '"')
                    {
                        // 与 CSV 一致：双引号内连续两个双引号表示一个字面双引号。
                        if (i + 1 < raw.Length && raw[i + 1] == '"')
                        {
                            builder.Append('"');
                            i += 2;
                            continue;
                        }

                        closed = true;
                        i++;
                        break;
                    }

                    builder.Append(c);
                    i++;
                }

                if (!closed)
                {
                    error = T(
                        "SERIAL_ASCII_ 后的字符串缺少结束双引号（包含空格的字符串需用双引号包裹，例如 SERIAL_ASCII_\"analogRead A1\"）",
                        "Text after SERIAL_ASCII_ is missing its closing double quote (wrap strings containing spaces in double quotes, e.g. SERIAL_ASCII_\"analogRead A1\")");
                    return true;
                }

                if (i != raw.Length)
                {
                    error = T(
                        "SERIAL_ASCII_ 后的字符串在结束双引号后还有多余内容（字符串内的双引号请写成两个双引号）",
                        "Unexpected text after the closing double quote in SERIAL_ASCII_ (write a literal double quote inside the string as two double quotes)");
                    return true;
                }

                payload = builder.ToString();
            }
            else
            {
                if (raw.Any(char.IsWhiteSpace))
                {
                    error = T(
                        "SERIAL_ASCII_ 后的字符串包含空格时必须用双引号包裹，例如 SERIAL_ASCII_\"analogRead A1\"",
                        "Text after SERIAL_ASCII_ contains spaces; wrap it in double quotes, e.g. SERIAL_ASCII_\"analogRead A1\"");
                    return true;
                }

                payload = raw;
            }

            if (payload.Length == 0)
            {
                error = T(
                    "SERIAL_ASCII_ 后的字符串不能为空",
                    "Text after SERIAL_ASCII_ cannot be blank");
                return true;
            }

            foreach (char c in payload)
            {
                if (c > 0x7F)
                {
                    error = T(
                        "SERIAL_ASCII_ 后的字符串只能包含 ASCII 字符",
                        "Text after SERIAL_ASCII_ must contain only ASCII characters");
                    return true;
                }
            }

            serial = new SerialCommand(SerialPayloadKind.Ascii, payload, Encoding.ASCII.GetBytes(payload));
            return true;
        }

        return false;
    }

    private static string Shorten(string text) => text.Length <= 20 ? text : text[..20] + "…";
}

/// <summary>
/// 串口参数：默认 115200 波特率、8 数据位、无校验、1 停止位（8N1）、无流控。
/// 同时负责把用户输入的串口号规范化为 COMx（接受 COM3、com3、COM03 或纯数字 3）。
/// </summary>
public static class SerialPortSettings
{
    public const int DefaultBaudRate = 115200;
    public const int DataBits = 8;
    public const int MinPortNumber = 1;
    public const int MaxPortNumber = 256;

    private static string T(string chinese, string english) => UiText.Pick(chinese, english);

    /// <summary>规范化串口号：接受 COM3（不区分大小写、允许前导零）或纯数字 3，输出 COMx。</summary>
    public static bool TryNormalizePortName(string? raw, out string portName, out string? error)
    {
        portName = string.Empty;
        error = null;
        string text = (raw ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            error = T(
                "不能为空（命令中使用 SERIAL_HEX_ 或 SERIAL_ASCII_ 时必须填写）",
                "Cannot be blank (required when SERIAL_HEX_ or SERIAL_ASCII_ is used)");
            return false;
        }

        string digits = text.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
            ? text[3..]
            : text;

        if (digits.Length == 0 || !digits.All(char.IsAsciiDigit))
        {
            error = T(
                "格式无效（请输入 COM3 或 3 这样的串口号，范围 COM1–COM256）",
                "Invalid format (enter e.g. COM3 or 3, range COM1-COM256)");
            return false;
        }

        if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int number)
            || number < MinPortNumber
            || number > MaxPortNumber)
        {
            error = T(
                "超出范围（有效范围 COM1–COM256）",
                "Out of range (valid range COM1-COM256)");
            return false;
        }

        portName = "COM" + number.ToString(CultureInfo.InvariantCulture);
        return true;
    }
}

/// <summary>执行计划中的一条串口步骤：StepIndex 为 Steps 中的 0 起始下标，RowNumber 为界面行号。</summary>
public sealed record SerialPlanCommand(int StepIndex, int RowNumber, SerialCommand Command);

/// <summary>
/// Run 预检得到的串口使用情况：
///  - UsesSerial：执行计划中至少有一条以 SERIAL_HEX_ / SERIAL_ASCII_ 开头的步骤；
///  - Commands：语法合法的串口步骤（按执行计划顺序）；
///  - Errors：语法非法的串口命令（定位到行与“命令字符串”字段）。
/// 只有执行计划内实际会执行的步骤参与检查；空白占位行、命令留空的 _LOOP / GOTO_LOOP 纯标记行与 GOTO_LOOP 之后不可达的行不检查。
/// </summary>
public sealed record SerialPlanCheck(
    bool UsesSerial,
    IReadOnlyList<SerialPlanCommand> Commands,
    IReadOnlyList<ValidationIssue> Errors);

/// <summary>扫描执行计划中的步骤，解析串口命令并校验负载格式；不访问真实串口。</summary>
public static class SerialPlanInspector
{
    public static SerialPlanCheck Inspect(ExecutionPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        var commands = new List<SerialPlanCommand>();
        var errors = new List<ValidationIssue>();
        bool usesSerial = false;

        for (int i = 0; i < plan.Steps.Count; i++)
        {
            MacroStep step = plan.Steps[i];
            if (!SerialCommandParser.TryParse(step.Command, out SerialCommand? serial, out string? error))
            {
                continue;
            }

            usesSerial = true;
            if (serial is null)
            {
                errors.Add(new ValidationIssue(
                    step.RowNumber,
                    MacroField.Command,
                    error ?? UiText.Pick("串口命令无效", "Invalid serial command")));
            }
            else
            {
                commands.Add(new SerialPlanCommand(i, step.RowNumber, serial));
            }
        }

        return new SerialPlanCheck(usesSerial, commands, errors);
    }
}
