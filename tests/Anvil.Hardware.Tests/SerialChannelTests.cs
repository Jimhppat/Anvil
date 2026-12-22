using System.Collections.Concurrent;
using System.IO.Ports;
using Anvil.Hardware.Channels;
using Anvil.Hardware.Channels.Serial;
using Anvil.Kernel.Connectivity;
using Microsoft.Extensions.Time.Testing;

namespace Anvil.Hardware.Tests;

public class SerialChannelTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Missing_or_busy_port_retries_until_usb_cable_is_replugged()
    {
        var time = new FakeTimeProvider();
        var attempts = 0;
        var ports = new ConcurrentQueue<FakeSerialPort>();
        await using var channel = new SerialChannel(
            new SerialChannelOptions { PortName = "COM3" },
            _ =>
            {
                var port = new FakeSerialPort
                {
                    OnOpen = () =>
                    {
                        var current = Interlocked.Increment(ref attempts);
                        if (current == 1)
                        {
                            throw new FileNotFoundException("COM3 未插入");
                        }

                        if (current == 2)
                        {
                            throw new UnauthorizedAccessException("驱动尚未释放 COM3");
                        }
                    },
                };
                ports.Enqueue(port);
                return port;
            },
            time: time);
        var states = ChannelTestKit.TrackStates(channel.Connection);

        channel.Connection.Connect();
        await ChannelTestKit.WaitForAsync(states, channel.Connection, ConnectionState.WaitingToRetry);
        time.Advance(TimeSpan.FromSeconds(1));

        await ChannelTestKit.WaitForAsync(states, channel.Connection, ConnectionState.WaitingToRetry);
        time.Advance(TimeSpan.FromSeconds(2));

        await ChannelTestKit.WaitForAsync(states, channel.Connection, ConnectionState.Connected);
        Assert.Equal(3, attempts);
        Assert.Equal(2, ports.Count(p => p.IsDisposed));
    }

    [Fact]
    public async Task Unsupported_port_faults_without_retrying()
    {
        var time = new FakeTimeProvider();
        await using var channel = new SerialChannel(
            new SerialChannelOptions { PortName = "COM3" },
            _ => new FakeSerialPort { OnOpen = () => throw new PlatformNotSupportedException("不支持串口") },
            time: time);
        var states = ChannelTestKit.TrackStates(channel.Connection);

        channel.Connection.Connect();

        await ChannelTestKit.WaitForAsync(states, channel.Connection, ConnectionState.Faulted);
    }

    [Fact]
    public async Task Single_slave_timeout_keeps_rs485_bus_connected_for_other_slaves()
    {
        var time = new FakeTimeProvider();
        var port = new FakeSerialPort();
        port.OnWriteAsync = (request, _) =>
        {
            // 从站 1 正常回包；从站 2 掉电不回包。
            if (request.Span[0] == 0x01)
            {
                port.EnqueueIncoming([0x01, 0xAA]);
            }

            return Task.CompletedTask;
        };
        await using var channel = new SerialChannel(
            new SerialChannelOptions { PortName = "COM4", IoTimeout = TimeSpan.FromSeconds(1) },
            _ => port,
            time: time);
        var states = ChannelTestKit.TrackStates(channel.Connection);
        channel.Connection.Connect();
        await ChannelTestKit.WaitForAsync(states, channel.Connection, ConnectionState.Connected);

        var slave2Task = channel.ExchangeBytesAsync(
            new byte[] { 0x02, 0x03 },
            responseLength: 2,
            cancellationToken: TestToken);
        await AdvanceUntilCompletedAsync(time, slave2Task);
        await Assert.ThrowsAsync<TimeoutException>(() => slave2Task);

        Assert.False(port.IsDisposed);
        Assert.Equal(ConnectionState.Connected, channel.Connection.State);

        var slave1Reply = await channel.ExchangeBytesAsync(
            new byte[] { 0x01, 0x03 },
            responseLength: 2,
            cancellationToken: TestToken).Guarded();
        Assert.Equal([0x01, 0xAA], slave1Reply);
    }

    [Fact]
    public async Task Inter_frame_delay_waits_between_back_to_back_frames()
    {
        var time = new FakeTimeProvider();
        var port = new FakeSerialPort();
        port.OnWriteAsync = (_, _) =>
        {
            port.EnqueueIncoming([0x55]);
            return Task.CompletedTask;
        };
        await using var channel = new SerialChannel(
            new SerialChannelOptions
            {
                PortName = "COM5",
                InterFrameDelay = TimeSpan.FromMilliseconds(10),
            },
            _ => port,
            time: time);
        var states = ChannelTestKit.TrackStates(channel.Connection);
        channel.Connection.Connect();
        await ChannelTestKit.WaitForAsync(states, channel.Connection, ConnectionState.Connected);

        // 第 1 帧无需等待静默间隔。
        await channel.ExchangeBytesAsync(new byte[] { 0x01 }, responseLength: 1, cancellationToken: TestToken).Guarded();

        // 紧接着发第 2 帧：推进满 10ms 前不应发出。
        var second = channel.ExchangeBytesAsync(new byte[] { 0x02 }, responseLength: 1, cancellationToken: TestToken);
        await Task.Yield();
        time.Advance(TimeSpan.FromMilliseconds(5));
        await Task.Yield();
        Assert.False(second.IsCompleted);

        time.Advance(TimeSpan.FromMilliseconds(5));
        var reply = await second.Guarded();
        Assert.Equal([0x55], reply);
        Assert.Equal(2, port.DiscardCount);
    }

    [Fact]
    public void Invalid_serial_options_are_rejected()
    {
        Assert.Throws<ArgumentException>(() => new SerialChannelOptions { PortName = "" });
        Assert.Throws<ArgumentOutOfRangeException>(() => new SerialChannelOptions { PortName = "COM1", BaudRate = 0 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new SerialChannelOptions { PortName = "COM1", DataBits = 4 });
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new SerialChannelOptions { PortName = "COM1", StopBits = StopBits.None });
    }

    private static async Task AdvanceUntilCompletedAsync(FakeTimeProvider time, Task target)
    {
        using var guard = new CancellationTokenSource(ChannelTestKit.Guard);
        while (!target.IsCompleted && !guard.IsCancellationRequested)
        {
            await Task.Yield();
            time.Advance(TimeSpan.FromMilliseconds(250));
        }
    }
}
