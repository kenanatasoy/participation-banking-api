using System.Numerics;
using System.Text;

namespace ParticipationBanking.Domain;

/// <summary>
/// Turkish IBAN (26 chars): "TR" + 2 check digits + 5-digit bank code + reserve digit "0" + 16-digit account number.
/// Check digits follow ISO 13616 (mod 97). The bank code is fictional.
/// </summary>
public static class Iban
{
    public const string BankCode = "00999";

    public static string Create(long accountNumber)
    {
        if (accountNumber < 0 || accountNumber > 9_999_999_999_999_999)
        {
            throw new ArgumentOutOfRangeException(nameof(accountNumber));
        }

        var bban = BankCode + "0" + accountNumber.ToString("D16");
        var check = 98 - Mod97(bban + "TR00");
        return $"TR{check:D2}{bban}";
    }

    public static bool IsValid(string? iban)
    {
        if (string.IsNullOrWhiteSpace(iban))
        {
            return false;
        }

        var value = iban.Replace(" ", string.Empty).ToUpperInvariant();
        if (value.Length != 26 || !value.StartsWith("TR", StringComparison.Ordinal) || !value[2..].All(char.IsDigit))
        {
            return false;
        }

        return Mod97(value[4..] + value[..4]) == 1;
    }

    private static int Mod97(string input)
    {
        var digits = new StringBuilder(input.Length * 2);
        foreach (var c in input)
        {
            if (char.IsDigit(c))
            {
                digits.Append(c);
            }
            else
            {
                digits.Append(c - 'A' + 10);
            }
        }

        return (int)(BigInteger.Parse(digits.ToString()) % 97);
    }
}
