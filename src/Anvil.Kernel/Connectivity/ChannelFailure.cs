namespace Anvil.Kernel.Connectivity;

internal sealed record ChannelFailure(ErrorKind Kind, string Message, Exception? Exception);
