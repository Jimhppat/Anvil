using System.Reflection;
using System.Text;
using Anvil.Hardware.Channels;

namespace Anvil.Hardware.Tests;

public class ByteFramesTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public void Kernel_never_depends_on_hardware_layer()
    {
        var kernelRefs = Assembly.Load("Anvil.Kernel")
            .GetReferencedAssemblies()
            .Select(r => r.Name);

        Assert.DoesNotContain("Anvil.Hardware", kernelRefs);
    }

    [Fact]
    public async Task ReadUntilAsync_handles_sticky_packets_without_swallowing_next_frame()
    {
        using var stream = new MemoryStream(Encoding.ASCII.GetBytes("TEMP=25.6\r\nTEMP=26.1\r\n"));
        var delimiter = "\r\n"u8.ToArray();

        var first = await ByteFrames.ReadUntilAsync(stream, delimiter, cancellationToken: TestToken);
        var second = await ByteFrames.ReadUntilAsync(stream, delimiter, cancellationToken: TestToken);

        Assert.Equal("TEMP=25.6", Encoding.ASCII.GetString(first));
        Assert.Equal("TEMP=26.1", Encoding.ASCII.GetString(second));
    }

    [Fact]
    public async Task ReadUntilAsync_rejects_oversized_frame()
    {
        using var stream = new MemoryStream(Encoding.ASCII.GetBytes("123456789\r\n"));

        await Assert.ThrowsAsync<InvalidDataException>(
            () => ByteFrames.ReadUntilAsync(stream, "\r\n"u8.ToArray(), maxLength: 5, TestToken));
    }

    [Fact]
    public async Task ReadUntilAsync_throws_end_of_stream_when_closed_mid_frame()
    {
        using var stream = new MemoryStream(Encoding.ASCII.GetBytes("PARTIAL"));

        await Assert.ThrowsAsync<EndOfStreamException>(
            () => ByteFrames.ReadUntilAsync(stream, "\r\n"u8.ToArray(), cancellationToken: TestToken));
    }
}
