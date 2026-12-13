using IdentityService.Modules.M01Login.PasswordReset.Mail;
using Xunit;

namespace IdentityService.Tests;

/// <summary>NEW-13 (ADR-18 §2.10, T-009): montador dos e-mails, sem infraestrutura. Dados de exemplo gerados.</summary>
[Trait("Fase", "NEW13")]
public class PasswordResetModelosTests
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    private static string SampleCode()
    {
        var chars = new char[8];
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = Alphabet[Random.Shared.Next(Alphabet.Length)];
        }

        return new string(chars, 0, 4) + "-" + new string(chars, 4, 4);
    }

    private static IEnumerable<string> AllParts(PasswordResetEmailContent c) => [c.Subject, c.Html, c.Text];

    [Fact]
    public void AC_007_2_Codigo_PortuguesComCodigoEValidadeSemLink()
    {
        var code = SampleCode();
        var email = PasswordResetEmailTemplates.Code(code, TimeSpan.FromMinutes(30));

        Assert.Equal("Seu código para redefinir a senha do Portal B2B", email.Subject);
        foreach (var body in new[] { email.Html, email.Text })
        {
            Assert.Contains(code, body);
            Assert.Contains("vale por 30 minutos", body);
            Assert.Contains("só pode ser usado uma vez", body);
            Assert.Contains("ignore este e-mail", body);
            Assert.Contains("Nunca compartilhe este código", body);
            Assert.DoesNotContain("{{", body);
        }

        foreach (var part in AllParts(email))
        {
            Assert.DoesNotContain("http", part, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("www.", part, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("href", part, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("<img", part, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("lang=\"pt-BR\"", email.Html);

        // A validade segue a configuração (PASSWORD_RESET_CODE_TTL_MINUTES).
        Assert.Contains("vale por 45 minutos", PasswordResetEmailTemplates.Code(code, TimeSpan.FromMinutes(45)).Text);
    }

    [Fact]
    public void AC_007_2_Codigo_ForaDoFormato_RecusadoSemOValorNaMensagem()
    {
        foreach (var bad in new[] { "", "ABCD1234", "abcd-1234", "ABCD-12345", "ABC-1234", "<scr-ipt>" })
        {
            var ex = Assert.Throws<ArgumentException>(() => PasswordResetEmailTemplates.Code(bad, TimeSpan.FromMinutes(30)));
            if (bad.Length > 0)
            {
                Assert.DoesNotContain(bad, ex.Message);
            }
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => PasswordResetEmailTemplates.Code(SampleCode(), TimeSpan.Zero));
    }

    [Fact]
    public void AC_007_3_SemSenhaSemNomeSemEmail()
    {
        // O montador nem recebe nome, senha ou e-mail; o teste confirma que nada disso aparece por acaso nos modelos.
        var name = "Nome" + Guid.NewGuid().ToString("N")[..8];
        var password = "Senha!" + Guid.NewGuid().ToString("N")[..10];
        var address = $"u{Guid.NewGuid():N}@example.test";

        var emails = new[]
        {
            PasswordResetEmailTemplates.Code(SampleCode(), TimeSpan.FromMinutes(30)),
            PasswordResetEmailTemplates.PasswordChanged(DateTimeOffset.UtcNow)
        };

        foreach (var part in emails.SelectMany(AllParts))
        {
            Assert.DoesNotContain(name, part);
            Assert.DoesNotContain(password, part);
            Assert.DoesNotContain(address, part);
            Assert.DoesNotContain("@", part);
            Assert.DoesNotContain("senha atual", part, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("nova senha", part, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("http", part, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void AC_011_1_Aviso_DataEHoraDeBrasiliaEOrientacaoDoAdministrador()
    {
        var changedAt = new DateTimeOffset(2026, 12, 8, 17, 30, 0, TimeSpan.Zero);
        var email = PasswordResetEmailTemplates.PasswordChanged(changedAt);

        Assert.Equal("Sua senha do Portal B2B foi alterada", email.Subject);
        foreach (var body in new[] { email.Html, email.Text })
        {
            Assert.Contains("foi redefinida em", body);
            Assert.Contains("08/12/2026 às 14:30 (horário de Brasília)", body);
            Assert.Contains("procure o administrador", body);
            Assert.DoesNotContain("{{", body);
        }
    }

    [Fact]
    public void T026_ModelosNovos_ComCodigoEValidade_SemLinkESemDadoPessoal()
    {
        var code = SampleCode();
        var emails = new[]
        {
            PasswordResetEmailTemplates.Compose(Modules.M01Login.PasswordReset.MailMessageKind.InviteCode, code, TimeSpan.FromHours(72), default),
            PasswordResetEmailTemplates.Compose(Modules.M01Login.PasswordReset.MailMessageKind.EmailChangeCode, code, TimeSpan.FromMinutes(30), default),
            PasswordResetEmailTemplates.Compose(Modules.M01Login.PasswordReset.MailMessageKind.EmailChangedNotice, null, default, DateTimeOffset.UtcNow)
        };

        Assert.Equal(3, emails.Select(e => e.Subject).Distinct().Count());
        Assert.Contains("vale por 72 horas", emails[0].Text);
        Assert.Contains("vale por 30 minutos", emails[1].Text);
        foreach (var email in emails.Take(2))
        {
            Assert.Contains(code, email.Html);
            Assert.Contains(code, email.Text);
        }

        foreach (var part in emails.SelectMany(AllParts))
        {
            Assert.DoesNotContain("{{", part);
            Assert.DoesNotContain("http", part, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("www.", part, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("href", part, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("<img", part, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("@", part);
        }

        Assert.Throws<ArgumentException>(() =>
            PasswordResetEmailTemplates.InviteCode("abcd-1234", TimeSpan.FromHours(72)));
    }
}
