using System.Net;
using System.Net.Sockets;
using System.Text;
using Anvil.Hardware.Channels;
using Anvil.Hardware.Channels.Tcp;
using Anvil.Kernel.Connectivity;

namespace Anvil.Hardware.Tests;

public class TcpChannelTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Exchanges_fragmented_frames_and_drains_stale_bytes()
    {
        using var listener = CreateLoopbackListener(out var port);
        await using var channel = CreateChannel(port);
        var states = ChannelTestKit.TrackStates(channel.Connection);

        var acceptTask = listener.AcceptTcpClientAsync(TestToken).AsTask();
        channel.Connection.Connect();
        using var serverClient = await acceptTask.Guarded();
        await ChannelTestKit.WaitForAsync(states, channel.Connection, ConnectionState.Connected);

        var serverStream = serverClient.GetStream();

        // 第 1 次多回 5 个残留字节，验证下次收发前自动排空。
        var seedStaleTask = Task.Run(
            async () =>
            {
                var seed = new byte[1];
                await serverStream.ReadExactlyAsync(seed, TestToken);
                await serverStream.WriteAsync("0STALE"u8.ToArray(), TestToken);
            },
            TestToken);
        var first = await channel.ExchangeBytesAsync(new byte[] { 0x3F }, responseLength: 1, cancellationToken: TestToken)
            .Guarded();
        await seedStaleTask.Guarded();
        Assert.Equal("0"u8.ToArray(), first);

        var serverTask = Task.Run(
            async () =>
            {
                var req = new byte[4];
                await serverStream.ReadExactlyAsync(req, TestToken);
                Assert.Equal("PING", Encoding.ASCII.GetString(req));

                // 故意拆成两段发送响应，验证半包重组。
                await serverStream.WriteAsync("PO"u8.ToArray(), TestToken);
                await Task.Yield();
                await serverStream.WriteAsync("NG\r\n"u8.ToArray(), TestToken);
            },
            TestToken);

        var reply = await channel.ExchangeUntilAsync("PING"u8.ToArray(), "\r\n"u8.ToArray(), cancellationToken: TestToken)
            .Guarded();
        await serverTask.Guarded();

        Assert.Equal("PONG", Encoding.ASCII.GetString(reply));
    }

    [Fact]
    public async Task Single_exchange_timeout_keeps_tcp_connection_alive_for_next_slave()
    {
        using var listener = CreateLoopbackListener(out var port);
        await using var channel = CreateChannel(port, ioTimeout: TimeSpan.FromMilliseconds(80));
        var states = ChannelTestKit.TrackStates(channel.Connection);

        var acceptTask = listener.AcceptTcpClientAsync(TestToken).AsTask();
        channel.Connection.Connect();
        using var serverClient = await acceptTask.Guarded();
        await ChannelTestKit.WaitForAsync(states, channel.Connection, ConnectionState.Connected);
        var serverStream = serverClient.GetStream();

        // 第 1 次请求：服务端不回包，模拟网关下单个从站掉电超时。
        var silentRead = Task.Run(
            async () =>
            {
                var req = new byte[2];
                await serverStream.ReadExactlyAsync(req, TestToken);
            },
            TestToken);

        await Assert.ThrowsAsync<TimeoutException>(
            () => channel.ExchangeBytesAsync(new byte[] { 0x02, 0x03 }, responseLength: 4, cancellationToken: TestToken));
        await silentRead.Guarded();
        Assert.Equal(ConnectionState.Connected, channel.Connection.State);

        // 第 2 次请求：复用同一条连接立即正常通信。
        var echoTask = Task.Run(
            async () =>
            {
                var req = new byte[2];
                await serverStream.ReadExactlyAsync(req, TestToken);
                await serverStream.WriteAsync(new byte[] { 0x01, 0x03, 0xAA, 0x55 }, TestToken);
            },
            TestToken);

        var response = await channel.ExchangeBytesAsync(
            new byte[] { 0x01, 0x03 },
            responseLength: 4,
            cancellationToken: TestToken).Guarded();
        await echoTask.Guarded();

        Assert.Equal([0x01, 0x03, 0xAA, 0x55], response);
    }

    [Fact]
    public async Task Peer_disconnect_triggers_automatic_reconnect()
    {
        using var listener = CreateLoopbackListener(out var port);
        await using var channel = CreateChannel(port);
        var states = ChannelTestKit.TrackStates(channel.Connection);

        var firstAccept = listener.AcceptTcpClientAsync(TestToken).AsTask();
        channel.Connection.Connect();
        var firstServer = await firstAccept.Guarded();
        await ChannelTestKit.WaitForAsync(states, channel.Connection, ConnectionState.Connected);

        // 服务端主动踢掉旧连接。
        firstServer.Close();
        var secondAccept = listener.AcceptTcpClientAsync(TestToken).AsTask();

        await Assert.ThrowsAsync<EndOfStreamException>(
            () => channel.ExchangeBytesAsync(new byte[] { 0x01 }, responseLength: 1, cancellationToken: TestToken));

        using var secondServer = await secondAccept.Guarded();
        await ChannelTestKit.WaitForAsync(states, channel.Connection, ConnectionState.Connected);

        var serverStream = secondServer.GetStream();
        var replyTask = Task.Run(
            async () =>
            {
                var buf = new byte[1];
                await serverStream.ReadExactlyAsync(buf, TestToken);
                await serverStream.WriteAsync(new byte[] { 0x7F }, TestToken);
            },
            TestToken);

        var result = await channel.ExchangeBytesAsync(
            new byte[] { 0x01 },
            responseLength: 1,
            cancellationToken: TestToken).Guarded();
        await replyTask.Guarded();
        Assert.Equal([0x7F], result);
    }

    [Fact]
    public void Invalid_tcp_options_are_rejected()
    {
        Assert.Throws<ArgumentException>(() => new TcpChannelOptions { Host = " ", Port = 502 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new TcpChannelOptions { Host = "127.0.0.1", Port = 0 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new TcpChannelOptions { Host = "127.0.0.1", Port = 70000 });
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new TcpChannelOptions { Host = "127.0.0.1", Port = 502, IoTimeout = TimeSpan.Zero });
    }

    [Fact]
    public async Task Synchronous_stream_read_and_write_exchange_bytes_cleanly()
    {
        using var listener = CreateLoopbackListener(out var port);
        await using var channel = CreateChannel(port);
        var states = ChannelTestKit.TrackStates(channel.Connection);

        var acceptTask = listener.AcceptTcpClientAsync(TestToken).AsTask();
        channel.Connection.Connect();
        using var server = await acceptTask.Guarded();
        await ChannelTestKit.WaitForAsync(states, channel.Connection, ConnectionState.Connected);

        var serverStream = server.GetStream();
        var echoTask = Task.Run(
            async () =>
            {
                var buf = new byte[2];
                await serverStream.ReadExactlyAsync(buf, TestToken);
                await serverStream.WriteAsync(new byte[] { buf[1], buf[0] }, TestToken);
            },
            TestToken);

        var echoed = await channel.ExchangeAsync(
            (stream, _) =>
            {
                Assert.Throws<ArgumentOutOfRangeException>(() => stream.Read(new byte[2], -1, 1));
                stream.Write([0x10, 0x20], 0, 2);
                var reply = new byte[2];
                var total = 0;
                while (total < reply.Length)
                {
                    total += stream.Read(reply, total, reply.Length - total);
                }

                return Task.FromResult(reply);
            },
            cancellationToken: TestToken).Guarded();

        await echoTask.Guarded();
        Assert.Equal([0x20, 0x10], echoed);
    }

    private static TcpListener CreateLoopbackListener(out int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        port = ((IPEndPoint)listener.LocalEndpoint).Port;
        return listener;
    }

    private static TcpChannel CreateChannel(int port, TimeSpan? ioTimeout = null) => new(
        new TcpChannelOptions
        {
            Host = "127.0.0.1",
            Port = port,
            IoTimeout = ioTimeout ?? TimeSpan.FromSeconds(2),
            Policy = new ConnectionPolicy
            {
                InitialRetryDelay = TimeSpan.FromMilliseconds(20),
                MaxRetryDelay = TimeSpan.FromMilliseconds(50),
            },
        });
}
