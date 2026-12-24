using Xunit;

namespace AuthGateway.Tests;

/// <summary>Quais logins merecem atenção (REQ-005): as regras, no relógio exato.</summary>
public class LoginHighlightsTests
{
    private const string Aqui = "198.51.100.1", La = "198.51.100.2";
    private static readonly DateTimeOffset Inicio = new(2026, 11, 2, 22, 0, 0, TimeSpan.Zero);

    private static AccountEvent Em(int segundos, string tipo, string? ip = Aqui, string? motivo = null) =>
        new(Guid.NewGuid(), tipo, Inicio.AddSeconds(segundos), ip, motivo);

    private static LoginHighlight[] Achar(double agora, params AccountEvent[] eventos) =>
        [.. LoginHighlights.Find([.. eventos.OrderByDescending(e => e.At)], Inicio.AddSeconds(agora))];

    /// <summary>O Identity grava a hora em segundos inteiros: o prazo vale até o fim do segundo.</summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(299, false)]
    [InlineData(300, false)]
    [InlineData(300.999, false)]
    [InlineData(301, true)]
    [InlineData(86400, true)]
    public void Senha_certa_sem_o_segundo_fator_espera_os_5_minutos(double agora, bool destaca)
    {
        var parou = Em(0, "LOGIN_MFA_REQUIRED");
        var achados = Achar(agora, parou);
        Assert.Equal(destaca ? [new LoginHighlight(LoginProblem.StoppedAtSecondFactor, parou.At, Aqui)] : [], achados);
    }

    [Theory]
    [InlineData(0, Aqui, false)]
    [InlineData(300, Aqui, false)]
    [InlineData(301, Aqui, true)]
    [InlineData(10, La, true)]
    [InlineData(-1, Aqui, true)] // entrou antes, e não com esta senha
    public void Login_completo_do_mesmo_ip_no_prazo_e_normal(int entrou, string ip, bool destaca) =>
        Assert.Equal(destaca ? 1 : 0, Achar(3600, Em(0, "LOGIN_MFA_REQUIRED"), Em(entrou, "LOGIN_SUCCESS", ip)).Length);

    [Fact]
    public void Um_login_completo_cobre_as_senhas_digitadas_pouco_antes_dele()
    {
        var velho = Em(-400, "LOGIN_MFA_REQUIRED");
        Assert.Equal(velho.At, Assert.Single(Achar(3600, velho, Em(0, "LOGIN_MFA_REQUIRED"), Em(20, "LOGIN_MFA_REQUIRED"), Em(40, "LOGIN_SUCCESS"))).At);
    }

    [Theory]
    [InlineData("account_suspended", LoginProblem.SuspendedAccount)]
    [InlineData("temporary_password_expired", LoginProblem.ExpiredTemporaryPassword)]
    public void Senha_certa_recusada_e_destaque_sempre(string motivo, LoginProblem problema)
    {
        var recusado = Em(0, "LOGIN_FAILED", motivo: motivo);
        Assert.Equal([new(problema, recusado.At, Aqui)], Achar(0, recusado, Em(5, "LOGIN_SUCCESS"), Em(6, "PASSWORD_CHANGED")));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(-1, true)]
    [InlineData(0, false)]
    [InlineData(86400, false)]
    public void Senha_temporaria_sem_troca_depois_e_destaque(int? trocou, bool destaca)
    {
        var eventos = new List<AccountEvent> { Em(0, "LOGIN_FAILED", motivo: "temporary_password") };
        if (trocou is { } quando)
            eventos.Add(Em(quando, "PASSWORD_CHANGED", La));
        Assert.Equal(destaca ? [LoginProblem.UnusedTemporaryPassword] : [], Achar(90000, [.. eventos]).Select(d => d.Problem));
    }

    [Fact]
    public void Convite_aceito_tambem_cria_a_senha() =>
        Assert.Empty(Achar(90000, Em(0, "LOGIN_FAILED", motivo: "temporary_password"), Em(60, "INVITE_ACCEPTED")));

    [Fact]
    public void Login_normal_e_senha_errada_nunca_sao_destaque()
    {
        Assert.Empty(Achar(90000, Em(0, "LOGIN_SUCCESS"), Em(1, "LOGIN_FAILED"), Em(2, "LOGIN_FAILED", motivo: "novo_motivo"), Em(3, "PASSWORD_CHANGED"), Em(4, "OUTRO")));
        Assert.Empty(Achar(0));
    }

    [Fact]
    public void Do_mais_novo_ao_mais_antigo() =>
        Assert.Equal([2, 1, 0], Achar(3600, Em(0, "LOGIN_FAILED", motivo: "account_suspended"), Em(2, "LOGIN_FAILED", motivo: "temporary_password"), Em(1, "LOGIN_MFA_REQUIRED"))
            .Select(d => (d.At - Inicio).TotalSeconds));
}
