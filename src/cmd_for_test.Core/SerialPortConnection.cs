using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CmdForTest.Core;

/// <summary>串口操作（打开/配置/发送）失败的基类，Message 已按当前界面语言生成。</summary>
public abstract class SerialPortException : Exception
{
    public string PortName { get; }
    public int ErrorCode { get; }

    protected SerialPortException(string portName, int errorCode, string message)
        : base(message)
    {
        PortName = portName;
        ErrorCode = errorCode;
    }
}

/// <summary>串口无法打开或无法按 115200 8N1 配置时抛出。</summary>
public sealed class SerialPortOpenException : SerialPortException
{
    public SerialPortOpenException(string portName, int errorCode)
        : base(portName, errorCode, BuildMessage(portName, errorCode))
    {
    }

    private static string BuildMessage(string portName, int errorCode)
    {
        string native = new Win32Exception(errorCode).Message;
        return UiText.Pick(
            $"串口 {portName} 无法打开：{native}（错误 {errorCode}）。请确认串口号正确、设备已连接且未被其他程序占用。",
            $"Serial port {portName} cannot be opened: {native} (error {errorCode}). Make sure the port number is correct, the device is connected, and it is not in use by another program.");
    }
}

/// <summary>向已打开的串口写入数据失败时抛出。</summary>
public sealed class SerialPortWriteException : SerialPortException
{
    public SerialPortWriteException(string portName, int errorCode)
        : base(portName, errorCode, BuildMessage(portName, errorCode))
    {
    }

    private static string BuildMessage(string portName, int errorCode)
    {
        string native = new Win32Exception(errorCode).Message;
        return UiText.Pick(
            $"向串口 {portName} 发送数据失败：{native}（错误 {errorCode}）",
            $"Failed to send data to serial port {portName}: {native} (error {errorCode})");
    }
}

/// <summary>
/// 基于 Win32 通信 API 的串口连接（不依赖 System.IO.Ports NuGet 包）。
/// 固定使用 115200 波特率、8 数据位、无校验、1 停止位（8N1）、无流控；
/// 在 Run 校验通过后打开一次，宏运行期间复用，结束/停止/出错时关闭。
/// </summary>
public sealed class SerialPortConnection : IDisposable
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint OpenExisting = 3;
    private const int ErrorSemTimeout = 121;

    // DCB.Flags 位定义（Win32 dcb.h）
    private const uint FBinary = 0x0001;
    private const uint FParity = 0x0002;
    private const uint FOutxCtsFlow = 0x0004;
    private const uint FOutxDsrFlow = 0x0008;
    private const uint FDtrControlMask = 0x0030;
    private const uint FDsrSensitivity = 0x0040;
    private const uint FOutX = 0x0100;
    private const uint FInX = 0x0200;
    private const uint FErrorChar = 0x0400;
    private const uint FNull = 0x0800;
    private const uint FRtsControlMask = 0x3000;
    private const uint FAbortOnError = 0x4000;
    private const uint DtrControlEnable = 1u << 4;
    private const uint RtsControlEnable = 1u << 12;

    private readonly object _writeLock = new();
    private SafeFileHandle? _handle;

    public string PortName { get; }
    public int BaudRate { get; }

    private SerialPortConnection(string portName, int baudRate, SafeFileHandle handle)
    {
        PortName = portName;
        BaudRate = baudRate;
        _handle = handle;
    }

    public bool IsOpen => _handle is { IsInvalid: false, IsClosed: false };

    /// <summary>打开并配置串口（默认 115200 8N1）。失败时抛出 <see cref="SerialPortOpenException"/>。</summary>
    public static SerialPortConnection Open(string portName, int baudRate = SerialPortSettings.DefaultBaudRate)
    {
        if (!SerialPortSettings.TryNormalizePortName(portName, out string normalized, out string? error))
        {
            throw new ArgumentException(error, nameof(portName));
        }

        if (baudRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(baudRate));
        }

        IntPtr raw = CreateFileW(
            @"\\.\" + normalized,
            GenericRead | GenericWrite,
            0,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);
        if (raw == IntPtr.Zero || raw == new IntPtr(-1))
        {
            throw new SerialPortOpenException(normalized, Marshal.GetLastWin32Error());
        }

        var handle = new SafeFileHandle(raw, ownsHandle: true);
        try
        {
            Configure(handle, normalized, baudRate);
            ConfigureTimeouts(handle, normalized);
            return new SerialPortConnection(normalized, baudRate, handle);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>把字节写入串口并等待发送完成。失败时抛出 <see cref="SerialPortWriteException"/>。</summary>
    public void Write(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        lock (_writeLock)
        {
            SafeFileHandle handle = _handle ?? throw new ObjectDisposedException(nameof(SerialPortConnection));
            if (handle.IsInvalid || handle.IsClosed)
            {
                throw new ObjectDisposedException(nameof(SerialPortConnection));
            }

            if (data.Length == 0)
            {
                return;
            }

            if (!WriteFile(handle, data, (uint)data.Length, out uint written, IntPtr.Zero))
            {
                throw new SerialPortWriteException(PortName, Marshal.GetLastWin32Error());
            }

            if (written != (uint)data.Length)
            {
                throw new SerialPortWriteException(PortName, ErrorSemTimeout);
            }

            if (!FlushFileBuffers(handle))
            {
                throw new SerialPortWriteException(PortName, Marshal.GetLastWin32Error());
            }
        }
    }

    public void Dispose()
    {
        lock (_writeLock)
        {
            SafeFileHandle? handle = _handle;
            _handle = null;
            handle?.Dispose();
        }
    }

    private static void Configure(SafeFileHandle handle, string portName, int baudRate)
    {
        DCB dcb = default;
        dcb.DCBlength = (uint)Marshal.SizeOf<DCB>();
        if (!GetCommState(handle, ref dcb))
        {
            throw new SerialPortOpenException(portName, Marshal.GetLastWin32Error());
        }

        dcb.DCBlength = (uint)Marshal.SizeOf<DCB>();
        dcb.BaudRate = (uint)baudRate;
        dcb.ByteSize = (byte)SerialPortSettings.DataBits;
        dcb.Parity = 0;   // NOPARITY
        dcb.StopBits = 0; // ONESTOPBIT
        dcb.Flags &= ~(FParity | FOutxCtsFlow | FOutxDsrFlow | FDsrSensitivity
            | FOutX | FInX | FErrorChar | FNull | FAbortOnError
            | FDtrControlMask | FRtsControlMask);
        dcb.Flags |= FBinary | DtrControlEnable | RtsControlEnable;
        dcb.wReserved = 0;
        dcb.XonLim = 0;
        dcb.XoffLim = 0;
        dcb.XonChar = 0;
        dcb.XoffChar = 0;
        dcb.ErrorChar = 0;
        dcb.EofChar = 0;
        dcb.EvtChar = 0;
        dcb.wReserved1 = 0;

        if (!SetCommState(handle, ref dcb))
        {
            throw new SerialPortOpenException(portName, Marshal.GetLastWin32Error());
        }
    }

    private static void ConfigureTimeouts(SafeFileHandle handle, string portName)
    {
        COMMTIMEOUTS timeouts = default;
        // 非重叠写入的总超时（毫秒），避免串口异常时无限阻塞宏执行。
        timeouts.WriteTotalTimeoutConstant = 5000;
        if (!SetCommTimeouts(handle, ref timeouts))
        {
            throw new SerialPortOpenException(portName, Marshal.GetLastWin32Error());
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DCB
    {
        public uint DCBlength;
        public uint BaudRate;
        public uint Flags;
        public ushort wReserved;
        public ushort XonLim;
        public ushort XoffLim;
        public byte ByteSize;
        public byte Parity;
        public byte StopBits;
        public sbyte XonChar;
        public sbyte XoffChar;
        public sbyte ErrorChar;
        public sbyte EofChar;
        public sbyte EvtChar;
        public ushort wReserved1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct COMMTIMEOUTS
    {
        public uint ReadIntervalTimeout;
        public uint ReadTotalTimeoutMultiplier;
        public uint ReadTotalTimeoutConstant;
        public uint WriteTotalTimeoutMultiplier;
        public uint WriteTotalTimeoutConstant;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetCommState(SafeFileHandle hFile, ref DCB lpDCB);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetCommState(SafeFileHandle hFile, ref DCB lpDCB);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetCommTimeouts(SafeFileHandle hFile, ref COMMTIMEOUTS lpCommTimeouts);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(
        SafeFileHandle hFile,
        byte[] lpBuffer,
        uint nNumberOfBytesToWrite,
        out uint lpNumberOfBytesWritten,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FlushFileBuffers(SafeFileHandle hFile);
}
