using System.Buffers.Binary;
using System.Text;

namespace PhantomDM.BrowserIntegration;

/// <summary>Framing/transport problem on the native-messaging channel.</summary>
public sealed class NativeMessagingException(string message) : Exception(message);

/// <summary>
/// Browser Native Messaging wire protocol: each message is a 4-byte
/// little-endian length prefix followed by that many bytes of UTF-8 JSON,
/// over stdin/stdout. Nothing else may ever be written to stdout.
/// </summary>
public static class NativeMessagingProtocol
{
    /// <summary>Hard cap on one incoming message (media lists included).</summary>
    public const int MaxMessageBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Reads one message. Returns null on clean EOF at a message boundary
    /// (browser closed the port). Throws <see cref="NativeMessagingException"/>
    /// on a truncated frame or an oversize length prefix — after that the
    /// stream cannot be resynchronized, so the host replies and exits.
    /// </summary>
    public static async Task<string?> ReadMessageAsync(
        Stream input, CancellationToken cancellationToken = default)
    {
        var header = new byte[4];
        var headerBytes = await ReadUpToAsync(input, header, cancellationToken).ConfigureAwait(false);
        if (headerBytes == 0)
        {
            return null; // clean EOF
        }

        if (headerBytes < 4)
        {
            throw new NativeMessagingException("Truncated native-messaging length prefix.");
        }

        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length < 0 || length > MaxMessageBytes)
        {
            throw new NativeMessagingException(
                $"Native-messaging message length {length} exceeds the {MaxMessageBytes}-byte limit.");
        }

        var payload = new byte[length];
        var payloadBytes = await ReadUpToAsync(input, payload, cancellationToken).ConfigureAwait(false);
        if (payloadBytes < length)
        {
            throw new NativeMessagingException("Truncated native-messaging payload.");
        }

        return Encoding.UTF8.GetString(payload);
    }

    public static async Task WriteMessageAsync(
        Stream output, string json, CancellationToken cancellationToken = default)
    {
        var payload = Encoding.UTF8.GetBytes(json);
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await output.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> ReadUpToAsync(
        Stream input, byte[] buffer, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await input
                .ReadAsync(buffer.AsMemory(total), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }
}
