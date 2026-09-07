using BTCPayServer.Plugins.DepixApp.Services;
using Xunit;

namespace BTCPayServer.Plugins.DepixApp.Tests;

/// <summary>
/// The plugin validates the payer document before calling the DePix API so the
/// customer gets an immediate answer. Vectors below were checked against the API's
/// own validator (public/checkout-utils.js in depix-backend) — keep them in sync.
/// </summary>
public class TaxNumberTests
{
    [Theory]
    [InlineData("52998224725", "52998224725")]
    [InlineData("529.982.247-25", "52998224725")]
    [InlineData("  529.982.247-25  ", "52998224725")]
    [InlineData("11222333000181", "11222333000181")]
    [InlineData("11.222.333/0001-81", "11222333000181")]
    // Receita Federal's published example of the 2026 alphanumeric CNPJ format.
    [InlineData("12.ABC.345/01-DE-35", "12ABC34501DE35")]
    [InlineData("12abc34501de35", "12ABC34501DE35")]
    public void Valid_documents_are_normalized(string input, string expected)
    {
        var result = TaxNumber.Validate(input);

        Assert.True(result.Valid, result.Error);
        Assert.Equal(expected, result.Normalized);
        Assert.Equal("", result.Error);
    }

    [Theory]
    [InlineData("52998224726", "CPF inválido.")]
    [InlineData("11111111111", "CPF inválido.")]
    [InlineData("00000000000", "CPF inválido.")]
    [InlineData("12ABC34501DE36", "CNPJ inválido.")]
    [InlineData("11222333000182", "CNPJ inválido.")]
    [InlineData("AAAAAAAAAAAAAA", "CNPJ inválido.")]
    // Check digits of a CNPJ must be numeric even in the alphanumeric format.
    [InlineData("12ABC34501DEAB", "CNPJ inválido.")]
    public void Wrong_check_digits_are_rejected(string input, string expectedError)
    {
        var result = TaxNumber.Validate(input);

        Assert.False(result.Valid);
        Assert.Equal(expectedError, result.Error);
        Assert.Equal("", result.Normalized);
    }

    [Theory]
    [InlineData("1234567890123")]
    [InlineData("abc")]
    [InlineData("529982247250")]
    [InlineData("5299822472")]
    public void Wrong_length_gets_the_format_hint(string input)
    {
        var result = TaxNumber.Validate(input);

        Assert.False(result.Valid);
        Assert.Equal("CPF ou CNPJ inválido. Use 11 dígitos (CPF) ou 14 caracteres (CNPJ).", result.Error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Empty_input_asks_for_the_document(string? input)
    {
        var result = TaxNumber.Validate(input);

        Assert.False(result.Valid);
        Assert.Equal("Informe o CPF ou CNPJ.", result.Error);
    }
}

public class TaxNumberDisplayTests
{
    [Theory]
    [InlineData("52998224725", "***.982.247-**")]
    [InlineData("11222333000181", "**.222.333/0001-**")]
    [InlineData("12ABC34501DE35", "**.ABC.345/01DE-**")]
    public void Mask_keeps_enough_to_recognise_the_document(string normalized, string expected)
    {
        Assert.Equal(expected, TaxNumber.Mask(normalized));
    }

    [Fact]
    public void Fingerprint_is_stable_and_does_not_contain_the_document()
    {
        var a = TaxNumber.Fingerprint("52998224725");

        Assert.Equal(a, TaxNumber.Fingerprint("52998224725"));
        Assert.NotEqual(a, TaxNumber.Fingerprint("11222333000181"));
        Assert.DoesNotContain("52998224725", a);
        Assert.Equal(64, a.Length);
    }
}
