# Pulsas.MeshCore

MeshCore wire-format codecs for packet framing, ADVERTs, GroupText, ACKs,
multipart headers and CONTROL discovery. No MQTT, hosting, or database dependencies.

TRACE interpretation, addressed-message cryptography, forwarding, and RF
simulation are not implemented.

## Example

```csharp
using Pulsas.MeshCore.Packets;

byte[] wire = Convert.FromHexString("0D0000120012");
string outcome = PacketCodec.Decode(wire)
    .Match(
        left: error => $"Malformed packet: {error.Kind} (length {error.Length})",
        right: packet => $"{packet.PacketType}: {Convert.ToHexString(packet.Payload.AsSpan())}"
    );
Console.WriteLine(outcome);
```

## Evidence and key handling

- Inspect support flags before interpreting preserved future versions or reserved
  path widths. TRACE path bytes are not ordinary hops.
- Parsing ADVERTs does not verify signatures. A valid signature does not prove freshness,
  location accuracy, outer-path integrity, or authenticated traversal.
- App-data fields are unverified claims. Partial decoding can retain usable fields;
  keep the original bytes because partial fields cannot reconstruct them.
- Dispose signing/channel keys. `ImportSeed` takes a 32-byte Ed25519 seed, not
  arbitrary firmware key serialization; callers protect and clear their inputs.
- The GroupText MAC provides no sender identity
  or replay protection; a channel hash is only a lookup hint.
- ACK bytes do not prove acknowledgment. Multipart decoding does not validate
  inner bodies, perform assembly, or imply forwarding.
- CONTROL discovery response keys, roles and reported request SNR are unsigned
  claims, not verified node identity or observer SNR.

## Tests

Tests use independent [ADVERT vectors](../../tests/fixtures/advert-vectors.md) and
frozen group-text vectors. Protocol reference: MeshCore
`81dbae592ffad40b4212bc0b37e82b38da08f4bc`. Firmware execution and installed NuGet
package consumption have not been verified.

The codec suite runs in `mise run check-dotnet`.
