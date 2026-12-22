using System.Net;
using System.Net.Sockets;
using Anvil.Hardware.Channels;
using Anvil.Hardware.Channels.Serial;
using Anvil.Hardware.Channels.Tcp;
using Anvil.Kernel.Connectivity;
using Microsoft.Extensions.Time.Testing;

namespace Anvil.Hardware.Tests;

/// <summary>验证多从站共一条总线、以及多条独立总线并存时互不干扰。</summary>
public class MultiBusTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Multiple_slaves_sharing_one_bus_are_serialized_without_packet_mixup()
    {
        var port = new FakeSerialPort();
        port.OnWriteAsync = async (request, token) =>
        {
            var slaveId = request.Span[0];
            await Task.Yield();
            port.EnqueueIncoming([slaveId, (byte)(slaveId ^ 0xFF)]);
        };

        await using var bus = new SerialChannel(new SerialChannelOptions { PortName = "COM10" }, _ => port);
        var states = ChannelTestKit.TrackStates(bus.Connection);
        bus.Connection.Connect();
        await ChannelTestKit.WaitForAsync(states, bus.Connection, ConnectionState.Connected);

        var tasks = Enumerable.Range(1, 24).Select(async index =>
        {
            var slaveId = (byte)((index % 4) + 1);
            var reply = await bus.ExchangeBytesAsync(
                new byte[] { slaveId, 0x03 },
                responseLength: 2,
                cancellationToken: TestToken);
            Assert.Equal([slaveId, (byte)(slaveId ^ 0xFF)], reply);
        });

        await Task.WhenAll(tasks).Guarded();
    }

    [Fact]
    public async Task Broken_bus_never_blocks_other_independent_serial_and_tcp_channels()
    {
        await using var brokenSerial = CreateBrokenSerialBus();
        await using var healthySerial = CreateEchoSerialBus();
        using var tcpListener = new TcpListener(IPAddress.Loopback, 0);
        tcpListener.Start();
        await using var healthyTcp = new TcpChannel(
            new TcpChannelOptions { Host = "127.0.0.1", Port = ((IPEndPoint)tcpListener.LocalEndpoint).Port });

        IByteChannel[] all = [brokenSerial, healthySerial, healthyTcp];
        var brokenStates = ChannelTestKit.TrackStates(brokenSerial.Connection);
        var serialStates = ChannelTestKit.TrackStates(healthySerial.Connection);
        var tcpStates = ChannelTestKit.TrackStates(healthyTcp.Connection);

        var acceptTask = tcpListener.AcceptTcpClientAsync(TestToken).AsTask();
        foreach (var ch in all)
        {
            ch.Connection.Connect();
        }

        using var tcpServer = await acceptTask.Guarded();
        await ChannelTestKit.WaitForAsync(brokenStates, brokenSerial.Connection, ConnectionState.WaitingToRetry);
        await ChannelTestKit.WaitForAsync(serialStates, healthySerial.Connection, ConnectionState.Connected);
        await ChannelTestKit.WaitForAsync(tcpStates, healthyTcp.Connection, ConnectionState.Connected);

        // 故障总线重连等待期间，其余串口总线和 TCP 通道照常收发。
        Assert.Equal(
            [0x05, 0x01],
            await healthySerial.ExchangeBytesAsync(new byte[] { 0x05 }, 2, cancellationToken: TestToken).Guarded());
        Assert.Equal([0x99], await VerifyTcpExchangeAsync(healthyTcp, tcpServer.GetStream()));

        await Task.WhenAll(all.Select(c => c.DisposeAsync().AsTask())).Guarded();
        Assert.All(all, c => Assert.Equal(ConnectionState.Disconnected, c.Connection.State));
    }

    private static SerialChannel CreateBrokenSerialBus() => new(
        new SerialChannelOptions { PortName = "COM_BROKEN" },
        _ => new FakeSerialPort { OnOpen = () => throw new FileNotFoundException("线被拔了") },
        time: new FakeTimeProvider());

    private static SerialChannel CreateEchoSerialBus()
    {
        var port = new FakeSerialPort();
        port.OnWriteAsync = (req, _) =>
        {
            port.EnqueueIncoming([req.Span[0], 0x01]);
            return Task.CompletedTask;
        };
        return new SerialChannel(new SerialChannelOptions { PortName = "COM_OK" }, _ => port);
    }

    private static async Task<byte[]> VerifyTcpExchangeAsync(TcpChannel channel, NetworkStream serverStream)
    {
        var serverEcho = Task.Run(
            async () =>
            {
                var buf = new byte[1];
                await serverStream.ReadExactlyAsync(buf, TestToken);
                await serverStream.WriteAsync(new byte[] { 0x99 }, TestToken);
            },
            TestToken);
        var reply = await channel.ExchangeBytesAsync(new byte[] { 0x10 }, 1, cancellationToken: TestToken).Guarded();
        await serverEcho.Guarded();
        return reply;
    }
}
