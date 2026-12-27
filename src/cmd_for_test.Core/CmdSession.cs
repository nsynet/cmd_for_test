using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace CmdForTest.Core;

/// <summary>cmd 进程未运行、意外退出或输入流不可用时抛出。</summary>
public sealed class CmdSessionExitedException : Exception
{
    public CmdSessionExitedException(string message) : base(message) { }
}

/// <summary>
/// 一个持久的 cmd.exe 会话（重定向 stdin/stdout/stderr）。
///
/// 为什么用持久会话：
///  - 交互输入和宏步骤共享同一个 cmd，cd / set 等状态在步骤之间保留；
///  - 交互输入由界面禁用，宏运行期间不会与手工输入交错。
///
/// 宏命令完成判定：
///  - 每条宏命令之后发送 `echo __CMDMACRO_&lt;guid&gt;__`；
///  - 从 stdout 中检测到一个唯一的结束标记，说明上一条命令已经执行完（cmd 串行执行命令行）；
///  - 标记本身会被过滤，不显示在终端里。
/// </summary>
public sealed class CmdSession : IDisposable
{
    private static string T(string chinese, string english) => UiText.Pick(chinese, english);

    private readonly object _gate = new();
    private readonly object _writeLock = new();
    private readonly object _emitLock = new();
    private readonly string _startDirectory;
    private readonly Encoding _encoding;

    private readonly StringBuilder _pendingMarkerText = new();
    private string? _activeMarker;
    private TaskCompletionSource<bool>? _activeMarkerCompletion;

    private Process? _process;
    private Stream? _stdin;
    private volatile bool _disposed;

    // 避免跨数据块拆分 CRLF 时在 RichTextBox 中产生双换行
    private bool _carryCarriageReturn;

    public event Action<string>? Output;
    public event Action? Exited;

    public CmdSession(string? startDirectory = null)
    {
        _encoding = GetConsoleEncoding();
        _startDirectory = string.IsNullOrWhiteSpace(startDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : startDirectory;
    }

    public Encoding Encoding => _encoding;

    public bool IsRunning
    {
        get
        {
            try
            {
                Process? process = _process;
                return process is not null && !_disposed && !process.HasExited;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>启动 cmd.exe（/Q /D /K：关闭回显、忽略 AutoRun、保持会话）。</summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsRunning)
        {
            return;
        }

        string comSpec = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
        string workingDirectory = Directory.Exists(_startDirectory)
            ? _startDirectory
            : Environment.CurrentDirectory;

        var startInfo = new ProcessStartInfo
        {
            FileName = comSpec,
            Arguments = "/Q /D /K",
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = _encoding,
            StandardErrorEncoding = _encoding,
        };

        var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException(T("无法启动 cmd.exe", "Failed to start cmd.exe"));
        }

        _process = process;
        _stdin = process.StandardInput.BaseStream;

        Task stdoutPump = Task.Run(() => PumpOutputAsync(process));
        Task stderrPump = Task.Run(() => PumpErrorAsync(process));
        _ = Task.Run(() => WatchExitAsync(process, stdoutPump, stderrPump));
    }

    /// <summary>发送一条交互命令（不等待完成，界面会在宏运行期间禁用输入）。</summary>
    public Task SendInteractiveAsync(string command, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        if (!IsRunning)
        {
            throw new CmdSessionExitedException(T("cmd 进程未运行", "cmd process is not running"));
        }

        string line = command ?? string.Empty;
        RaiseOutput($"> {line}\n");
        WriteEncodedLines(line);
        return Task.CompletedTask;
    }

    /// <summary>
    /// 执行一条宏命令并等待它结束（以结束标记为准）。
    /// 不解释命令的退出码：命令不存在等错误由 cmd 输出，宏会继续执行下一步。
    /// </summary>
    public async Task ExecuteAsync(string command, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        if (!IsRunning)
        {
            throw new CmdSessionExitedException(T("cmd 进程未运行", "cmd process is not running"));
        }

        string marker = "__CMDMACRO_" + Guid.NewGuid().ToString("N") + "__";
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_gate)
        {
            if (_activeMarkerCompletion is not null)
            {
                throw new InvalidOperationException(T(
                    "已有宏命令正在执行，不能同时执行第二条",
                    "A macro command is already running; cannot run another at the same time"));
            }

            _activeMarker = marker;
            _activeMarkerCompletion = completion;
            _pendingMarkerText.Clear();
        }

        RaiseOutput($"> {command}\n");

        try
        {
            WriteEncodedLines(command, "echo " + marker);
        }
        catch
        {
            ClearPendingMarker(completion);
            throw;
        }

        try
        {
            await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // 包括取消和 cmd 退出；确保不留下悬挂的标记状态
            ClearPendingMarker(completion);
            throw;
        }
    }

    /// <summary>强制结束 cmd 进程（及其子进程）。不触发自动重启，由调用方决定。</summary>
    public void Kill()
    {
        Process? process = _process;
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // 进程可能刚好已退出
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        Process? process = _process;
        _process = null;
        _stdin = null;

        if (process is not null)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // 忽略
            }

            try
            {
                process.Dispose();
            }
            catch
            {
                // 忽略
            }
        }

        TaskCompletionSource<bool>? pending;
        lock (_gate)
        {
            _activeMarker = null;
            _pendingMarkerText.Clear();
            pending = _activeMarkerCompletion;
            _activeMarkerCompletion = null;
        }

        pending?.TrySetException(new ObjectDisposedException(nameof(CmdSession)));
        Output = null;
        Exited = null;
    }

    /// <summary>把一段文本写入 cmd 的标准输入。参数允许多行，一次写出避免与标记指令交错。</summary>
    private void WriteEncodedLines(params string[] lines)
    {
        var builder = new StringBuilder();
        foreach (string line in lines)
        {
            builder.Append(line).Append("\r\n");
        }

        byte[] bytes = _encoding.GetBytes(builder.ToString());

        lock (_writeLock)
        {
            Stream? stdin = _stdin;
            if (stdin is null)
            {
                throw new CmdSessionExitedException(T("cmd 输入流不可用", "cmd input stream is unavailable"));
            }

            try
            {
                stdin.Write(bytes, 0, bytes.Length);
                stdin.Flush();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                throw new CmdSessionExitedException(T("无法向 cmd 发送命令：", "Failed to send command to cmd: ") + ex.Message);
            }
        }
    }

    private void ClearPendingMarker(TaskCompletionSource<bool> completion)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_activeMarkerCompletion, completion))
            {
                _activeMarker = null;
                _activeMarkerCompletion = null;
                _pendingMarkerText.Clear();
            }
        }
    }

    private async Task PumpOutputAsync(Process process)
    {
        char[] buffer = new char[4096];
        try
        {
            StreamReader reader = process.StandardOutput;
            while (true)
            {
                int count = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                if (count <= 0)
                {
                    break;
                }

                OnStdoutChunk(new string(buffer, 0, count));
            }
        }
        catch (Exception) when (_disposed)
        {
            // 主动关闭
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // 进程退出时管道关闭属于正常现象
        }
        catch (Exception ex)
        {
            if (!_disposed && !HasExitedSafe(process))
            {
                EmitRaw(T($"\n[读取 cmd 输出出错：{ex.Message}]\n", $"\n[Error reading cmd output: {ex.Message}]\n"));
            }
        }
    }

    private async Task PumpErrorAsync(Process process)
    {
        char[] buffer = new char[2048];
        try
        {
            StreamReader reader = process.StandardError;
            while (true)
            {
                int count = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                if (count <= 0)
                {
                    break;
                }

                EmitRaw(new string(buffer, 0, count));
            }
        }
        catch (Exception) when (_disposed)
        {
            // 主动关闭
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // 进程退出时管道关闭属于正常现象
        }
        catch (Exception ex)
        {
            if (!_disposed && !HasExitedSafe(process))
            {
                RaiseOutput(T($"\n[读取 cmd 错误输出出错：{ex.Message}]\n", $"\n[Error reading cmd stderr: {ex.Message}]\n"));
            }
        }
    }

    /// <summary>
    /// stdout 分块处理：无活动标记时直接输出；有标记时保留末尾 (标记长度-1) 个字符，
    /// 以确保跨数据块的标记也能被识别、过滤并使等待任务完成。
    /// </summary>
    private void OnStdoutChunk(string chunk)
    {
        string? emit = null;
        TaskCompletionSource<bool>? completed = null;

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            string? marker = _activeMarker;
            if (marker is null)
            {
                emit = chunk;
            }
            else
            {
                _pendingMarkerText.Append(chunk);
                string text = _pendingMarkerText.ToString();
                int index = text.IndexOf(marker, StringComparison.Ordinal);

                if (index >= 0)
                {
                    string before = text[..index];
                    string after = text[(index + marker.Length)..];
                    _pendingMarkerText.Clear();
                    emit = before + after;
                    _activeMarker = null;
                    completed = _activeMarkerCompletion;
                    _activeMarkerCompletion = null;
                }
                else
                {
                    int keep = Math.Min(marker.Length - 1, text.Length);
                    int emitCount = text.Length - keep;
                    if (emitCount > 0)
                    {
                        emit = text[..emitCount];
                        _pendingMarkerText.Remove(0, emitCount);
                    }
                }
            }
        }

        if (!string.IsNullOrEmpty(emit))
        {
            EmitRaw(emit);
        }

        completed?.TrySetResult(true);
    }

    private async Task WatchExitAsync(Process process, Task stdoutPump, Task stderrPump)
    {
        int exitCode = -1;
        try
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
            exitCode = process.ExitCode;
        }
        catch
        {
            // 进程对象可能已被释放
        }

        // 等输出泵尽量把剩余内容读完；最多等 2 秒，避免异常情况下永久阻塞
        try
        {
            await Task.WhenAll(stdoutPump, stderrPump).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            // 忽略
        }

        OnProcessExited(process, exitCode);
    }

    private void OnProcessExited(Process process, int exitCode)
    {
        string? tail = null;
        TaskCompletionSource<bool>? pending = null;

        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(process, _process))
            {
                return;
            }

            if (_activeMarkerCompletion is not null)
            {
                if (_pendingMarkerText.Length > 0)
                {
                    tail = _pendingMarkerText.ToString();
                    _pendingMarkerText.Clear();
                }

                _activeMarker = null;
                pending = _activeMarkerCompletion;
                _activeMarkerCompletion = null;
            }
        }

        if (!string.IsNullOrEmpty(tail))
        {
            EmitRaw(tail);
        }

        FlushCarryCarriageReturn();
        RaiseOutput(T($"\n[cmd 进程已退出（退出代码 {exitCode}）]\n", $"\n[cmd process exited (exit code {exitCode})]\n"));

        pending?.TrySetException(new CmdSessionExitedException(T(
            $"cmd 进程已退出（退出代码 {exitCode}），上一条命令可能未执行完成",
            $"cmd process exited (exit code {exitCode}); the previous command may not have completed")));

        try
        {
            Exited?.Invoke();
        }
        catch
        {
            // 订阅方异常不应影响后台任务
        }
    }

    /// <summary>把原始输出统一成 "\n" 换行；跨块的 CRLF 通过暂存末尾 '\r' 处理。</summary>
    private void EmitRaw(string text)
    {
        string normalized;
        lock (_emitLock)
        {
            if (_carryCarriageReturn)
            {
                text = "\r" + text;
                _carryCarriageReturn = false;
            }

            if (text.EndsWith('\r'))
            {
                _carryCarriageReturn = true;
                text = text[..^1];
            }

            normalized = text.Length == 0 ? string.Empty : text.Replace("\r\n", "\n").Replace('\r', '\n');
        }

        if (normalized.Length > 0)
        {
            RaiseOutput(normalized);
        }
    }

    private void FlushCarryCarriageReturn()
    {
        bool hadCarry;
        lock (_emitLock)
        {
            hadCarry = _carryCarriageReturn;
            _carryCarriageReturn = false;
        }

        if (hadCarry)
        {
            RaiseOutput("\n");
        }
    }

    private void RaiseOutput(string text)
    {
        try
        {
            Output?.Invoke(text);
        }
        catch
        {
            // 订阅方异常不应导致读取线程退出
        }
    }

    private static bool HasExitedSafe(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch
        {
            return true;
        }
    }

    private static Encoding GetConsoleEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        try
        {
            return Encoding.GetEncoding((int)GetOEMCP());
        }
        catch
        {
            return Encoding.Default;
        }
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetOEMCP();
}
