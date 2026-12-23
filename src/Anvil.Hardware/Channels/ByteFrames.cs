using System.Runtime.InteropServices;

namespace Anvil.Hardware.Channels;

/// <summary>字节流帧收发辅助方法。</summary>
public static class ByteFrames
{
    /// <summary>发送请求并读取指定字节数的完整响应。</summary>
    public static Task<byte[]> ExchangeBytesAsync(
        this IByteChannel channel,
        ReadOnlyMemory<byte> request,
        int responseLength,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentOutOfRangeException.ThrowIfNegative(responseLength);

        return channel.ExchangeAsync(
            async (stream, token) =>
            {
                if (!request.IsEmpty)
                {
                    await stream.WriteAsync(request, token).ConfigureAwait(false);
                    await stream.FlushAsync(token).ConfigureAwait(false);
                }

                var response = new byte[responseLength];
                if (responseLength > 0)
                {
                    await stream.ReadExactlyAsync(response, token).ConfigureAwait(false);
                }

                return response;
            },
            timeout,
            cancellationToken);
    }

    /// <summary>发送请求并一直读到指定结束符为止。</summary>
    public static Task<byte[]> ExchangeUntilAsync(
        this IByteChannel channel,
        ReadOnlyMemory<byte> request,
        ReadOnlyMemory<byte> delimiter,
        int maxLength = 4096,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ValidateDelimiter(delimiter, maxLength);

        return channel.ExchangeAsync(
            async (stream, token) =>
            {
                if (!request.IsEmpty)
                {
                    await stream.WriteAsync(request, token).ConfigureAwait(false);
                    await stream.FlushAsync(token).ConfigureAwait(false);
                }

                return await ReadUntilAsync(stream, delimiter, maxLength, token).ConfigureAwait(false);
            },
            timeout,
            cancellationToken);
    }

    /// <summary>读到指定结束符为止，返回内容不含结束符。</summary>
    public static async Task<byte[]> ReadUntilAsync(
        Stream stream,
        ReadOnlyMemory<byte> delimiter,
        int maxLength = 4096,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ValidateDelimiter(delimiter, maxLength);

        var buffer = new List<byte>();
        var single = new byte[1];
        var limit = checked(maxLength + delimiter.Length);

        while (true)
        {
            var read = await stream.ReadAsync(single, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException("连接在收到完整帧前已关闭。");
            }

            buffer.Add(single[0]);
            if (EndsWith(buffer, delimiter.Span))
            {
                var payloadLength = buffer.Count - delimiter.Length;
                return CollectionsMarshal.AsSpan(buffer)[..payloadLength].ToArray();
            }

            if (buffer.Count >= limit)
            {
                throw new InvalidDataException($"响应帧超过上限 {maxLength} 字节。");
            }
        }
    }

    private static void ValidateDelimiter(ReadOnlyMemory<byte> delimiter, int maxLength)
    {
        if (delimiter.IsEmpty)
        {
            throw new ArgumentException("结束符不能为空。", nameof(delimiter));
        }

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxLength, 0);
    }

    private static bool EndsWith(List<byte> buffer, ReadOnlySpan<byte> delimiter)
    {
        if (buffer.Count < delimiter.Length)
        {
            return false;
        }

        var offset = buffer.Count - delimiter.Length;
        for (var i = 0; i < delimiter.Length; i++)
        {
            if (buffer[offset + i] != delimiter[i])
            {
                return false;
            }
        }

        return true;
    }
}
