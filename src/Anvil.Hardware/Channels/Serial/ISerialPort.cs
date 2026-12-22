using System.IO.Ports;

namespace Anvil.Hardware.Channels.Serial;

/// <summary>底层物理串口的最小抽象，便于无硬件单测。</summary>
internal interface ISerialPort : IDisposable
{
    bool IsOpen { get; }

    Stream Stream { get; }

    void Open();

    void DiscardInputBuffer();
}

/// <summary>基于 SerialPort 的真实物理串口实现。</summary>
internal sealed class SystemSerialPort : ISerialPort
{
    private readonly SerialPort _port;
    private int _disposed;

    public SystemSerialPort(SerialChannelOptions options)
    {
        var timeoutMs = (int)Math.Min(int.MaxValue, Math.Ceiling(options.IoTimeout.TotalMilliseconds));
        _port = new SerialPort(options.PortName, options.BaudRate, options.Parity, options.DataBits, options.StopBits)
        {
            Handshake = options.Handshake,
            DtrEnable = options.DtrEnable,
            RtsEnable = options.RtsEnable,
            ReadTimeout = timeoutMs,
            WriteTimeout = timeoutMs,
        };
    }

    public bool IsOpen => _port.IsOpen;

    public Stream Stream
    {
        get
        {
            EnsureOpen();
            try
            {
                return _port.BaseStream;
            }
            catch (InvalidOperationException ex) when (!_port.IsOpen)
            {
                throw new IOException("串口已关闭。", ex);
            }
        }
    }

    public void Open() => _port.Open();

    public void DiscardInputBuffer()
    {
        EnsureOpen();
        try
        {
            _port.DiscardInBuffer();
        }
        catch (InvalidOperationException ex) when (!_port.IsOpen)
        {
            throw new IOException("串口已关闭。", ex);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            if (_port.IsOpen)
            {
                _port.Close();
            }
        }
        finally
        {
            _port.Dispose();
        }
    }

    private void EnsureOpen()
    {
        if (!_port.IsOpen)
        {
            throw new IOException("串口已关闭。");
        }
    }
}
