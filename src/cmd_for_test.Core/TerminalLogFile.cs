using System.Globalization;
using System.Text;

namespace CmdForTest.Core;

/// <summary>
/// 终端日志文件：保存到指定目录（界面传入 exe 所在目录），文件名使用本地时间
/// “年-月-日-小时-分钟-秒钟.log”（例如 2026-12-26-09-08-07.log），
/// 内容为 UTF-8（带 BOM）纯文本并立即刷新。
/// 同一秒内重复创建时追加写入同一文件，避免覆盖。
/// </summary>
public sealed class TerminalLogFile : IDisposable
{
    public const string FileNameFormat = "yyyy-MM-dd-HH-mm-ss";
    public const string FileExtension = ".log";

    private static readonly byte[] Utf8Bom = { 0xEF, 0xBB, 0xBF };

    private readonly object _sync = new();
    private readonly string _filePath;
    private StreamWriter? _writer;

    private TerminalLogFile(string filePath, StreamWriter writer)
    {
        _filePath = filePath;
        _writer = writer;
    }

    public string FilePath => _filePath;

    /// <summary>按本地时间生成日志文件名（yyyy-MM-dd-HH-mm-ss.log）。</summary>
    public static string BuildFileName(DateTime localTime) =>
        localTime.ToString(FileNameFormat, CultureInfo.InvariantCulture) + FileExtension;

    /// <summary>在 directory 下创建（或打开）以 localTime 命名的日志文件。失败时抛出 IO/权限相关异常。</summary>
    public static TerminalLogFile Create(string directory, DateTime localTime)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new ArgumentException("Directory cannot be blank.", nameof(directory));
        }

        string fullDirectory = Path.GetFullPath(directory);
        Directory.CreateDirectory(fullDirectory);
        string filePath = Path.Combine(fullDirectory, BuildFileName(localTime));

        var stream = new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.Read);
        try
        {
            // 新建（或空文件）时写入 UTF-8 BOM，方便记事本等工具正确识别中文；已有内容的同秒文件直接追加。
            if (stream.Length == 0)
            {
                stream.Write(Utf8Bom, 0, Utf8Bom.Length);
            }

            var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
            {
                AutoFlush = true,
            };
            return new TerminalLogFile(filePath, writer);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>追加文本（原样写入，不追加时间戳或换行）。空文本直接忽略。</summary>
    public void Append(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        lock (_sync)
        {
            if (_writer is null)
            {
                throw new ObjectDisposedException(nameof(TerminalLogFile));
            }

            _writer.Write(text);
            _writer.Flush();
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _writer?.Dispose();
            _writer = null;
        }
    }
}
