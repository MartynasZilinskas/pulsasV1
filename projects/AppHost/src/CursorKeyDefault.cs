using System.Security.Cryptography;
using Aspire.Hosting.Publishing;

internal class CursorKeyDefault : ParameterDefault
{
    public override string GetDefaultValue() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    public override void WriteToManifest(ManifestPublishingContext context) =>
        throw new NotSupportedException("Cursor key generation is for local runs only.");
}
