using System.Security.Cryptography;
using System.Text;
using IdentityService.Modules.M01Login.SegundoFator;
using IdentityService.Tests.Fixtures;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace IdentityService.Tests;

/// <summary>TOTP (RFC 6238) e cifra do segredo (ADR-27 §2.6).</summary>
[Trait("Fase", "Pessoal")]
[Trait("Category", "unit")]
public class SegundoFatorTotpTests
{
    private static readonly byte[] Secret = Encoding.ASCII.GetBytes("12345678901234567890");
    private static readonly Guid Account = Guid.NewGuid();

    private static DateTimeOffset At(long seconds) => DateTimeOffset.FromUnixTimeSeconds(seconds);

    private static AesGcmSecretProtector Protector(string? key) => AesGcmSecretProtector.Resolve(
        new ConfigurationBuilder().AddInMemoryCollection([new(AesGcmSecretProtector.KeyVariable, key)]).Build());

    private static string NewKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    [Theory]
    [InlineData(59, "287082")]
    [InlineData(1111111109, "081804")]
    [InlineData(1234567890, "005924")]
    public void Vetores_da_RFC_6238(long seconds, string code)
    {
        Assert.Equal(code, Totp.Compute(Secret, seconds / 30));
        Assert.Equal(seconds / 30, Totp.Match(Secret, code, At(seconds), 0));
    }

    [Fact]
    public void Match_aceita_um_passo_de_tolerancia_e_so_passo_maior_que_o_ultimo()
    {
        var now = At(1234567890);
        var step = 1234567890L / 30;

        foreach (var delta in new[] { -1, 0, 1 })
            Assert.Equal(step + delta, Totp.Match(Secret, Totp.Compute(Secret, step + delta), now, 0));
        foreach (var delta in new[] { -2, 2 })
            Assert.Null(Totp.Match(Secret, Totp.Compute(Secret, step + delta), now, 0));

        Assert.Null(Totp.Match(Secret, Totp.Compute(Secret, step), now, step));
        Assert.Null(Totp.Match(Secret, Totp.Compute(Secret, step - 1), now, step));
        Assert.Equal(step + 1, Totp.Match(Secret, Totp.Compute(Secret, step + 1), now, step));
    }

    [Theory]
    [InlineData("005 924")]
    [InlineData("  005924 ")]
    [InlineData("0 0 5 9 2 4")]
    public void Match_ignora_espaco_no_codigo(string code) =>
        Assert.Equal(1234567890 / 30, Totp.Match(Secret, code, At(1234567890), 0));

    /// <summary>Com o passo menor, o mesmo código ainda valeria para o maior. Passos achados por busca com este segredo.</summary>
    [Theory]
    [InlineData(910737, 910738, 910737)] // anterior ou atual, e o seguinte
    [InlineData(910737, 910738, 910738)]
    [InlineData(153567, 153569, 153568)] // os dois extremos da tolerância
    public void Match_devolve_o_maior_passo_quando_dois_tem_o_mesmo_codigo(long lower, long higher, long current)
    {
        var code = Totp.Compute(Secret, lower);
        Assert.Equal(code, Totp.Compute(Secret, higher));

        Assert.Equal(higher, Totp.Match(Secret, code, At(current * 30), 0));
        Assert.Null(Totp.Match(Secret, code, At(current * 30), higher));
    }

    [Theory]
    [InlineData("")]
    [InlineData("5924")]
    [InlineData("0005924")]
    [InlineData("00592é")]
    [InlineData("00592٤")]
    [InlineData("005\t924")]
    [InlineData("005\u00a0924")]
    [InlineData("005-924")]
    public void Match_recusa_codigo_fora_do_formato(string code) =>
        Assert.Null(Totp.Match(Secret, code, At(1234567890), 0));

    [Fact]
    public void Base32_segue_a_RFC_4648() =>
        Assert.Equal("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", Totp.ToBase32(Secret));

    [Fact]
    public void Cifra_usa_nonce_novo_prende_a_conta_e_acusa_alteracao()
    {
        var protector = Protector(NewKey());
        var first = protector.Protect(Secret, Account);
        var second = protector.Protect(Secret, Account);

        Assert.Equal(Secret, protector.Unprotect(first, Account));
        Assert.NotEqual(first[..12], second[..12]);
        Assert.Equal(-1, first.AsSpan().IndexOf(Secret));

        Assert.ThrowsAny<CryptographicException>(() => protector.Unprotect(first, Guid.NewGuid()));
        Assert.ThrowsAny<CryptographicException>(() => Protector(NewKey()).Unprotect(first, Account));
        Assert.ThrowsAny<CryptographicException>(() => protector.Unprotect(first[..10], Account));
        first[^1] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => protector.Unprotect(first, Account));
    }

    [Fact]
    public void Codigo_do_auxiliar_sobrevive_a_virada_do_passo_no_relogio_real()
    {
        var last = DateTimeOffset.FromUnixTimeSeconds(30 * 60_000_000 - 1); // o passo vira um segundo depois
        var code = Totp.Compute(Secret, SegundoFator.ProximoPasso(last, stopped: false, lastStep: 0));
        Assert.NotNull(Totp.Match(Secret, code, last, 0));
        Assert.NotNull(Totp.Match(Secret, code, last.AddSeconds(1), 0));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("isto-nao-e-base64!")]
    [InlineData("Y2hhdmUtY3VydGE=")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void Chave_ausente_ou_invalida_falha_citando_so_o_nome(string? key)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Protector(key));
        Assert.Contains(AesGcmSecretProtector.KeyVariable, ex.ToString());
        if (!string.IsNullOrWhiteSpace(key))
            Assert.DoesNotContain(key, ex.ToString());
    }
}
