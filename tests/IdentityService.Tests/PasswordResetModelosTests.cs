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

        Assert.Equal("Seu código para redefinir a senha do Portal Allvz", email.Subject);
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

        Assert.Equal("Sua senha do Portal Allvz foi alterada", email.Subject);
        foreach (var body in new[] { email.Html, email.Text })
        {
            Assert.Contains("foi redefinida em", body);
            Assert.Contains("08/12/2026 às 14:30 (horário de Brasília)", body);
            Assert.Contains("procure o administrador", body);
            Assert.DoesNotContain("{{", body);
        }
    }

    private const string Convite = "https://portal.example.test/convite";

    private static PasswordResetEmailContent Montar(Modules.M01Login.PasswordReset.MailMessageKind kind, string? code, TimeSpan validity = default) =>
        PasswordResetEmailTemplates.Compose(kind, code, validity, DateTimeOffset.UtcNow, Convite);

    [Fact]
    public void T026_ModelosNovos_ComCodigoEValidade_SemDadoPessoal()
    {
        var code = SampleCode();
        var emails = new[]
        {
            Montar(Modules.M01Login.PasswordReset.MailMessageKind.InviteCode, code, TimeSpan.FromHours(72)),
            Montar(Modules.M01Login.PasswordReset.MailMessageKind.EmailChangeCode, code, TimeSpan.FromMinutes(30)),
            Montar(Modules.M01Login.PasswordReset.MailMessageKind.EmailChangedNotice, null)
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
            Assert.DoesNotContain("www.", part, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("<img", part, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("@", part);
        }

        Assert.Throws<ArgumentException>(() =>
            PasswordResetEmailTemplates.InviteCode("abcd-1234", TimeSpan.FromHours(72), Convite));
    }

    /// <summary>Decisão da pessoa em 2026-12-23: quem recebe conhece o portal, não o nome do serviço.</summary>
    [Fact]
    public void Todo_modelo_usa_o_nome_do_portal_no_assunto_no_titulo_no_corpo_e_na_assinatura()
    {
        var emails = Enum.GetValues<Modules.M01Login.PasswordReset.MailMessageKind>().Select(k => Montar(k, SampleCode(), TimeSpan.FromMinutes(30)))
            .Append(PasswordResetEmailTemplates.PasswordChanged(DateTimeOffset.UtcNow)).ToArray();
        Assert.Equal(5, emails.Length);
        foreach (var email in emails)
        {
            Assert.All(AllParts(email), p => Assert.DoesNotContain("Identity", p));
            Assert.Contains("Portal Allvz", email.Subject);
            Assert.Contains($"<title>{email.Subject}</title>", email.Html);
            Assert.EndsWith("\n\nPortal Allvz", email.Text.TrimEnd());
            Assert.Contains("<br>Portal Allvz</p>", email.Html);
            Assert.Equal(2, System.Text.RegularExpressions.Regex.Count(email.Text, "Portal Allvz"));
            Assert.Equal(3, System.Text.RegularExpressions.Regex.Count(email.Html, "Portal Allvz"));
        }
    }

    [Fact]
    public void T014d_SoOConviteTemLink_MesmoComOEnderecoDoPortalConfigurado()
    {
        foreach (var kind in Enum.GetValues<Modules.M01Login.PasswordReset.MailMessageKind>())
        {
            var links = AllParts(Montar(kind, SampleCode(), TimeSpan.FromMinutes(30)))
                .Count(p => p.Contains("http", StringComparison.OrdinalIgnoreCase) || p.Contains("href", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(kind == Modules.M01Login.PasswordReset.MailMessageKind.InviteCode ? 2 : 0, links);
        }

        Assert.All(AllParts(PasswordResetEmailTemplates.PasswordChanged(DateTimeOffset.UtcNow)), p => Assert.DoesNotContain("http", p));
    }

    [Fact]
    public void T014d_Convite_DizOndeEntrarNoTextoENoHtml_ESoOTrechoMuda()
    {
        const string antes = "Você recebeu um convite para acessar o Portal Allvz. Para ativar a sua conta, abra ";
        const string depois = ", digite o seu e-mail e o código abaixo e crie a sua senha.";
        const string code = "ABCD-2345";
        var email = PasswordResetEmailTemplates.InviteCode(code, TimeSpan.FromHours(72), Convite);

        Assert.Equal("Seu convite para o Portal Allvz", email.Subject);
        Assert.Equal(
            $"Olá,\n\n{antes}{Convite}{depois}\n\nSeu código é:\n\n    {code}\n\nEle vale por 72 horas e só pode ser usado uma vez.\n\n" +
            "Se você não esperava este convite, ignore este e-mail.\n\nNunca compartilhe este código com ninguém.\n\n" +
            "Esta é uma mensagem automática; não responda a este e-mail.\n\nPortal Allvz", email.Text.TrimEnd());
        Assert.Contains($"{antes}<a href=\"{Convite}\">{Convite}</a>{depois}</p>", email.Html);
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Count(email.Html, "<a "));
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Count(email.Html, code)); // o link não leva o código
    }

    [Fact]
    public void T014d_Convite_EnderecoEscapadoNoHtml()
    {
        var email = PasswordResetEmailTemplates.InviteCode(SampleCode(), TimeSpan.FromHours(72), "https://a\"b'c<d>&e/convite");

        const string escaped = "https://a&quot;b&#39;c&lt;d&gt;&amp;e/convite";
        Assert.Contains($"<a href=\"{escaped}\">{escaped}</a>", email.Html);
        Assert.Contains("abra https://a\"b'c<d>&e/convite, digite", email.Text);
    }
}
