using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.Acks;

namespace Pulsas.TrafficGenerator.Simulation;

// Synthetic peer wire helpers. Peer secrets are fixture keys derived from node IDs, so this
// is not MeshCore's ECDH and must never be used outside generated traffic. Payload sealing
// matches the standard group transform used by GroupTextCodec: a two-byte HMAC-SHA256 prefix
// over AES-128 block-transform ciphertext of zero-padded plaintext.
public static class PeerPackets
{
    public const int MacLength = 2;
    public const int BlockLength = 16;
    public const int MaximumTextLength = 160;

    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static ImmutableArray<byte> SharedSecret(string first, string second)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(first);
        ArgumentException.ThrowIfNullOrWhiteSpace(second);
        if (first == second)
        {
            throw new ArgumentException("A peer pair requires two distinct nodes.", nameof(second));
        }

        var (low, high) =
            string.CompareOrdinal(first, second) < 0 ? (first, second) : (second, first);
        return
        [
            .. SHA256.HashData(
                Encoding.UTF8.GetBytes($"Pulsas.TrafficGenerator/peer/v1/{low}/{high}")
            ),
        ];
    }

    public static ImmutableArray<byte> Tagged(ReadOnlySpan<byte> tag, ReadOnlySpan<byte> body)
    {
        if (tag.IsEmpty)
        {
            throw new ArgumentException("A tagged payload needs a tag.", nameof(tag));
        }

        return [.. tag, .. body];
    }

    public static ImmutableArray<byte> Request(uint timestamp, ReadOnlySpan<byte> request)
    {
        if (request.IsEmpty)
        {
            throw new ArgumentException("A request needs a body.", nameof(request));
        }

        Span<byte> tag = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(tag, timestamp);
        return Tagged(tag, request);
    }

    public static ImmutableArray<byte> Response(uint timestamp, ReadOnlySpan<byte> response)
    {
        if (response.IsEmpty)
        {
            throw new ArgumentException("A response needs a body.", nameof(response));
        }

        Span<byte> tag = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(tag, timestamp);
        return Tagged(tag, response);
    }

    // Mirrors BaseChatMesh::composeMsgPacket: timestamp, attempt flags, then NUL-terminated text.
    public static ImmutableArray<byte> Text(uint timestamp, byte attempt, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(attempt, 3);
        if (text.Contains('\0'))
        {
            throw new ArgumentException("Text cannot contain a NUL terminator.", nameof(text));
        }

        byte[] body;
        try
        {
            body = Utf8.GetBytes(text);
        }
        catch (EncoderFallbackException exception)
        {
            throw new ArgumentException("Text is not valid UTF-8.", nameof(text), exception);
        }

        if (body.Length is 0 or > MaximumTextLength)
        {
            throw new ArgumentOutOfRangeException(
                nameof(text),
                body.Length,
                $"Text must encode to 1..{MaximumTextLength} bytes."
            );
        }

        var plaintext = new byte[5 + body.Length + 1];
        BinaryPrimitives.WriteUInt32LittleEndian(plaintext, timestamp);
        plaintext[4] = attempt;
        body.CopyTo(plaintext, 5);
        return [.. plaintext];
    }

    // Mirrors Mesh::createPathReturn's decrypted body: encoded path length, path, extra type, extra.
    public static ImmutableArray<byte> PathBody(
        int pathWidth,
        ReadOnlySpan<byte> path,
        PacketType extraType,
        ReadOnlySpan<byte> extra
    )
    {
        if (pathWidth is < 1 or > 3)
        {
            throw new ArgumentOutOfRangeException(nameof(pathWidth));
        }

        if (path.Length % pathWidth != 0 || path.Length / pathWidth > 63)
        {
            throw new ArgumentException("Path must contain complete prefixes.", nameof(path));
        }

        if (extra.IsEmpty)
        {
            throw new ArgumentException("A path return needs extra content.", nameof(extra));
        }

        return
        [
            (byte)(((pathWidth - 1) << 6) | (path.Length / pathWidth)),
            .. path,
            (byte)extraType,
            .. extra,
        ];
    }

    // Truncated hash used by BaseChatMesh for plain text acknowledgments.
    public static ImmutableArray<byte> TextAckChecksum(
        ReadOnlySpan<byte> plaintext,
        ReadOnlySpan<byte> senderPublicKey
    )
    {
        if (plaintext.Length < 6 || senderPublicKey.IsEmpty)
        {
            throw new ArgumentException("A text payload and sender key are required.");
        }

        var end = plaintext[5..].IndexOf((byte)0);
        if (end < 0)
        {
            throw new ArgumentException("Plain text must be NUL-terminated.", nameof(plaintext));
        }

        var material = new byte[5 + end + senderPublicKey.Length];
        try
        {
            plaintext[..(5 + end)].CopyTo(material);
            senderPublicKey.CopyTo(material.AsSpan(5 + end));
            return [.. SHA256.HashData(material).AsSpan(..4)];
        }
        finally
        {
            CryptographicOperations.ZeroMemory(material);
        }
    }

    public static ImmutableArray<byte> Seal(
        ReadOnlySpan<byte> sharedSecret,
        ReadOnlySpan<byte> plaintext
    )
    {
        if (sharedSecret.Length != 32)
        {
            throw new ArgumentException(
                "Synthetic peer secrets are 32 bytes.",
                nameof(sharedSecret)
            );
        }

        if (plaintext.IsEmpty)
        {
            throw new ArgumentException("Sealed content cannot be empty.", nameof(plaintext));
        }

        var padded = new byte[(plaintext.Length + BlockLength - 1) / BlockLength * BlockLength];
        byte[]? ciphertext = null;
        try
        {
            plaintext.CopyTo(padded);
            ciphertext = Transform(sharedSecret, padded, encrypt: true);
            var mac = HMACSHA256.HashData(sharedSecret, ciphertext);
            return [.. mac.AsSpan(..MacLength), .. ciphertext];
        }
        finally
        {
            CryptographicOperations.ZeroMemory(padded);
            if (ciphertext is not null)
            {
                CryptographicOperations.ZeroMemory(ciphertext);
            }
        }
    }

    public static bool TryOpen(
        ReadOnlySpan<byte> sharedSecret,
        ReadOnlySpan<byte> sealedPayload,
        out byte[] plaintext
    )
    {
        plaintext = [];
        if (
            sharedSecret.Length != 32
            || sealedPayload.Length < MacLength + BlockLength
            || (sealedPayload.Length - MacLength) % BlockLength != 0
        )
        {
            return false;
        }

        var ciphertext = sealedPayload[MacLength..];
        var mac = HMACSHA256.HashData(sharedSecret, ciphertext);
        if (
            !CryptographicOperations.FixedTimeEquals(
                mac.AsSpan(..MacLength),
                sealedPayload[..MacLength]
            )
        )
        {
            return false;
        }

        plaintext = Transform(sharedSecret, ciphertext, encrypt: false);
        return true;
    }

    // Matches TransportKey::calcTransportCode: HMAC-SHA256 over the payload type and encrypted
    // payload, truncated to two bytes and excluding 0000/FFFF.
    public static ImmutableArray<byte> TransportCodes(
        PacketType type,
        string scope,
        ReadOnlySpan<byte> payload
    ) => [.. ConversationPackets.ScopeTransportCodes(scope, payload, type)];

    public static MeshCorePacket Datagram(
        PacketType type,
        RouteType route,
        byte destinationHash,
        byte sourceHash,
        ReadOnlySpan<byte> sealedPayload,
        ReadOnlySpan<byte> path = default,
        int pathWidth = 1,
        ReadOnlySpan<byte> transportCodes = default
    )
    {
        if (
            type
            is not (PacketType.Request or PacketType.Response or PacketType.Text or PacketType.Path)
        )
        {
            throw new ArgumentOutOfRangeException(nameof(type), type, "Unsupported datagram type.");
        }

        if (sealedPayload.IsEmpty)
        {
            throw new ArgumentException(
                "A datagram needs a sealed payload.",
                nameof(sealedPayload)
            );
        }

        return PacketCodec.Create(
            route,
            type,
            [destinationHash, sourceHash, .. sealedPayload],
            path,
            pathWidth,
            transportCodes
        );
    }

    public static MeshCorePacket AnonymousRequest(
        byte destinationHash,
        ReadOnlySpan<byte> senderPublicKey,
        ReadOnlySpan<byte> sealedPayload,
        RouteType route,
        ReadOnlySpan<byte> transportCodes = default
    )
    {
        if (senderPublicKey.Length != 32)
        {
            throw new ArgumentException("An anonymous request carries a 32-byte public key.");
        }

        if (sealedPayload.IsEmpty)
        {
            throw new ArgumentException("A request needs a sealed payload.", nameof(sealedPayload));
        }

        return PacketCodec.Create(
            route,
            PacketType.AnonymousRequest,
            [destinationHash, .. senderPublicKey, .. sealedPayload],
            transportCodes: transportCodes
        );
    }

    public static MeshCorePacket Ack(
        ReadOnlySpan<byte> checksum,
        RouteType route,
        ReadOnlySpan<byte> path = default,
        int pathWidth = 1,
        ReadOnlySpan<byte> transportCodes = default
    )
    {
        var payload = AckCodec
            .Encode(new([.. checksum]))
            .Match(
                left: error =>
                    throw new ArgumentException(
                        $"Invalid synthetic ACK: {error.Kind}.",
                        nameof(checksum)
                    ),
                right: bytes => bytes
            );
        return PacketCodec.Create(route, PacketType.Ack, payload, path, pathWidth, transportCodes);
    }

    private static byte[] Transform(
        ReadOnlySpan<byte> secret,
        ReadOnlySpan<byte> input,
        bool encrypt
    )
    {
        var key = secret[..16].ToArray();
        try
        {
            using var aes = Aes.Create();
            aes.Key = key;
            return encrypt
                ? aes.EncryptEcb(input, PaddingMode.None)
                : aes.DecryptEcb(input, PaddingMode.None);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }
}
