using System.Globalization;
using System.Text;

namespace Pulsas.PacketProcessing.Contracts.Paths;

public static class PacketSearchValues
{
    public const string AliasAlphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    public const int MinimumAliasLength = 10;
    public const int MinimumGroupAliasLength = 8;
    public const int EncodedDigestLength = 52;

    public static string FoldName(string name)
    {
        var folded = new StringBuilder(name.Length);
        foreach (var rune in name.Normalize(NormalizationForm.FormD).EnumerateRunes())
        {
            if (
                Rune.GetUnicodeCategory(rune)
                is not (
                    UnicodeCategory.NonSpacingMark
                    or UnicodeCategory.SpacingCombiningMark
                    or UnicodeCategory.EnclosingMark
                )
            )
            {
                folded.Append(Rune.ToLowerInvariant(rune).ToString());
            }
        }
        return folded.ToString().Normalize(NormalizationForm.FormC);
    }
}
