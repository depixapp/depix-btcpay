#nullable enable
using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace BTCPayServer.Plugins.DepixApp.Services;

/// <summary>
/// Validation of the payer document (CPF or CNPJ) with the same rules the DePix API applies
/// to <c>payer_tax_number</c>: a CPF is 11 digits, a CNPJ is 14 characters (numeric or the
/// Receita Federal alphanumeric format), both check-digit verified. Messages are in
/// Portuguese because they are shown to the payer.
/// </summary>
public static class TaxNumber
{
    public sealed record Result(bool Valid, string Normalized, string Error);

    /// <summary>
    /// Validates <paramref name="input"/>. <see cref="Result.Normalized"/> is the value to
    /// send to the API: formatting stripped and uppercased.
    /// </summary>
    public static Result Validate(string? input)
    {
        var raw = (input ?? "").Trim();
        if (raw.Length == 0)
            return Invalid("Informe o CPF ou CNPJ.");

        var stripped = new string(raw.Where(c => c is not ('.' or '-' or '/') && !char.IsWhiteSpace(c)).ToArray())
            .ToUpperInvariant();

        if (stripped.Length == 11 && stripped.All(IsDigit))
            return CpfCheckDigitsValid(stripped) ? new Result(true, stripped, "") : Invalid("CPF inválido.");

        if (stripped.Length == 14 && stripped.All(c => IsDigit(c) || IsUpperLetter(c)))
            return CnpjCheckDigitsValid(stripped) ? new Result(true, stripped, "") : Invalid("CNPJ inválido.");

        return Invalid("CPF ou CNPJ inválido. Use 11 dígitos (CPF) ou 14 caracteres (CNPJ).");
    }

    /// <summary>
    /// The form shown next to the QR so the payer can tell which document it was issued for
    /// without the page carrying the whole number: 529.982.247-25 → ***.982.247-**,
    /// 12.ABC.345/01-DE-35 → **.ABC.345/01DE-**.
    /// </summary>
    public static string Mask(string normalized)
    {
        return normalized.Length switch
        {
            11 => $"***.{normalized[3..6]}.{normalized[6..9]}-**",
            14 => $"**.{normalized[2..5]}.{normalized[5..8]}/{normalized[8..12]}-**",
            _ => new string('*', normalized.Length)
        };
    }

    /// <summary>
    /// What the prompt stores to recognise the same document on a later submission. A CPF
    /// has too little entropy for this to be secret; the point is only to keep the number
    /// itself out of the invoice blob.
    /// </summary>
    public static string Fingerprint(string normalized)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();

    private static Result Invalid(string error) => new(false, "", error);
    private static bool IsDigit(char c) => c is >= '0' and <= '9';
    private static bool IsUpperLetter(char c) => c is >= 'A' and <= 'Z';

    private static bool CpfCheckDigitsValid(string digits)
    {
        // Sequences like 111.111.111-11 pass the arithmetic but are not valid documents.
        if (digits.Distinct().Count() == 1)
            return false;
        var d = digits.Select(c => c - '0').ToArray();
        return d[9] == CheckDigit(d, 9, i => 10 - i)
            && d[10] == CheckDigit(d, 10, i => 11 - i);
    }

    // Alphanumeric CNPJ: each character contributes its ASCII code minus 48 ('0'→0 … '9'→9,
    // 'A'→17 … 'Z'→42). The two check digits themselves stay numeric.
    private static bool CnpjCheckDigitsValid(string chars)
    {
        if (chars.Distinct().Count() == 1)
            return false;
        if (!IsDigit(chars[12]) || !IsDigit(chars[13]))
            return false;
        var v = chars.Select(c => c - '0').ToArray();
        int[] w1 = [5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2];
        int[] w2 = [6, 5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2];
        return v[12] == CheckDigit(v, 12, i => w1[i])
            && v[13] == CheckDigit(v, 13, i => w2[i]);
    }

    private static int CheckDigit(int[] values, int length, Func<int, int> weight)
    {
        var sum = 0;
        for (var i = 0; i < length; i++)
            sum += values[i] * weight(i);
        var rem = sum % 11;
        return rem < 2 ? 0 : 11 - rem;
    }
}
