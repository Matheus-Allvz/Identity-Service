using IdentityService.Modules.M01Login;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IdentityService.Tests;

/// <summary>
/// Gestão de usuários, T-005: C1, a regra única de status da conta (TDD §4.6.1, REQ-005, RT-6, ADR-19, ADR-26).
/// Tabela-verdade completa (4 status × 6 perguntas), a normalização do <c>status_before_delete</c> e a equivalência
/// entre a versão em memória e a versão em expressão (filtro/gravação condicional).
/// </summary>
[Trait("Fase", "GestaoUsuarios")]
public class M01RegraStatusContaTests
{
    private static readonly UserStatus[] AllStatuses = Enum.GetValues<UserStatus>();
    private static readonly ReactivationPath[] AllPaths = Enum.GetValues<ReactivationPath>();

    [Fact]
    public void Tabela_cobre_exatamente_os_4_status_do_enum()
    {
        Assert.Equal([UserStatus.ACTIVE, UserStatus.LOCKED, UserStatus.SUSPENDED, UserStatus.DELETED], AllStatuses);
    }

    // Pergunta 1: pode tentar login / troca de senha?
    [Theory]
    [InlineData(UserStatus.ACTIVE, LoginAttemptTreatment.Proceed)]
    [InlineData(UserStatus.LOCKED, LoginAttemptTreatment.CheckLock)]
    [InlineData(UserStatus.SUSPENDED, LoginAttemptTreatment.RejectAsSuspended)]
    [InlineData(UserStatus.DELETED, LoginAttemptTreatment.TreatAsNonexistent)]
    public void P1_tentativa_de_login(UserStatus status, LoginAttemptTreatment expected)
    {
        Assert.Equal(expected, AccountStatusRule.LoginAttempt(status));
    }

    // Pergunta 2: conta falha de senha?
    [Theory]
    [InlineData(UserStatus.ACTIVE, true)]
    [InlineData(UserStatus.LOCKED, true)]
    [InlineData(UserStatus.SUSPENDED, false)]
    [InlineData(UserStatus.DELETED, false)]
    public void P2_conta_falha_de_senha(UserStatus status, bool expected)
    {
        Assert.Equal(expected, AccountStatusRule.CountsPasswordFailure(status));
        Assert.Equal(expected, Eval(AccountStatusRule.CountsPasswordFailureFilter(), status));
    }

    // Pergunta 3: renova / troca contexto / impersonation / CheckUserAsync?
    [Theory]
    [InlineData(UserStatus.ACTIVE, true)]
    [InlineData(UserStatus.LOCKED, true)]
    [InlineData(UserStatus.SUSPENDED, false)]
    [InlineData(UserStatus.DELETED, false)]
    public void P3_usa_sessao(UserStatus status, bool expected)
    {
        Assert.Equal(expected, AccountStatusRule.CanUseSession(status));
        Assert.Equal(expected, Eval(AccountStatusRule.CanUseSessionFilter(), status));
    }

    // Pergunta 4: recebe código de reset / convite?
    [Theory]
    [InlineData(UserStatus.ACTIVE, true)]
    [InlineData(UserStatus.LOCKED, true)]
    [InlineData(UserStatus.SUSPENDED, false)]
    [InlineData(UserStatus.DELETED, false)]
    public void P4_recebe_codigo(UserStatus status, bool expected)
    {
        Assert.Equal(expected, AccountStatusRule.CanReceiveCode(status));
        Assert.Equal(expected, Eval(AccountStatusRule.CanReceiveCodeFilter(), status));
    }

    // Pergunta 5: pode ser reativado por PATCH de status, reemissão, reset, destravamento?
    // ACTIVE ("—"): o caminho roda sem mudar o status; LOCKED: sim; SUSPENDED: só PATCH; DELETED: nunca.
    [Theory]
    [InlineData(UserStatus.ACTIVE, ReactivationPath.StatusPatch, true)]
    [InlineData(UserStatus.ACTIVE, ReactivationPath.TemporaryPasswordReissue, true)]
    [InlineData(UserStatus.ACTIVE, ReactivationPath.PasswordReset, true)]
    [InlineData(UserStatus.ACTIVE, ReactivationPath.Unlock, true)]
    [InlineData(UserStatus.LOCKED, ReactivationPath.StatusPatch, true)]
    [InlineData(UserStatus.LOCKED, ReactivationPath.TemporaryPasswordReissue, true)]
    [InlineData(UserStatus.LOCKED, ReactivationPath.PasswordReset, true)]
    [InlineData(UserStatus.LOCKED, ReactivationPath.Unlock, true)]
    [InlineData(UserStatus.SUSPENDED, ReactivationPath.StatusPatch, true)]
    [InlineData(UserStatus.SUSPENDED, ReactivationPath.TemporaryPasswordReissue, false)]
    [InlineData(UserStatus.SUSPENDED, ReactivationPath.PasswordReset, false)]
    [InlineData(UserStatus.SUSPENDED, ReactivationPath.Unlock, false)]
    [InlineData(UserStatus.DELETED, ReactivationPath.StatusPatch, false)]
    [InlineData(UserStatus.DELETED, ReactivationPath.TemporaryPasswordReissue, false)]
    [InlineData(UserStatus.DELETED, ReactivationPath.PasswordReset, false)]
    [InlineData(UserStatus.DELETED, ReactivationPath.Unlock, false)]
    public void P5_reativacao(UserStatus status, ReactivationPath path, bool expected)
    {
        Assert.Equal(expected, AccountStatusRule.CanBeReactivated(status, path));
        Assert.Equal(expected, Eval(AccountStatusRule.CanBeReactivatedFilter(path), status));
    }

    [Fact]
    public void P5_tabela_cobre_todos_os_caminhos()
    {
        Assert.Equal(
            [ReactivationPath.StatusPatch, ReactivationPath.TemporaryPasswordReissue, ReactivationPath.PasswordReset, ReactivationPath.Unlock],
            AllPaths);
    }

    // Pergunta 6: aparece em listagem e detalhe?
    [Theory]
    [InlineData(UserStatus.ACTIVE, true)]
    [InlineData(UserStatus.LOCKED, true)]
    [InlineData(UserStatus.SUSPENDED, true)]
    [InlineData(UserStatus.DELETED, false)]
    public void P6_aparece_em_listagem(UserStatus status, bool expected)
    {
        Assert.Equal(expected, AccountStatusRule.AppearsInListing(status));
        Assert.Equal(expected, Eval(AccountStatusRule.AppearsInListingFilter(), status));
    }

    [Fact]
    public void DELETED_nao_e_utilizavel_em_nenhuma_pergunta()
    {
        Assert.Equal(LoginAttemptTreatment.TreatAsNonexistent, AccountStatusRule.LoginAttempt(UserStatus.DELETED));
        Assert.False(AccountStatusRule.CountsPasswordFailure(UserStatus.DELETED));
        Assert.False(AccountStatusRule.CanUseSession(UserStatus.DELETED));
        Assert.False(AccountStatusRule.CanReceiveCode(UserStatus.DELETED));
        Assert.False(AccountStatusRule.AppearsInListing(UserStatus.DELETED));
        Assert.All(AllPaths, path => Assert.False(AccountStatusRule.CanBeReactivated(UserStatus.DELETED, path)));
    }

    // ADR-26: valor gravado em status_before_delete ao excluir (LOCKED normalizado para ACTIVE).
    [Theory]
    [InlineData(UserStatus.ACTIVE, UserStatus.ACTIVE)]
    [InlineData(UserStatus.LOCKED, UserStatus.ACTIVE)]
    [InlineData(UserStatus.SUSPENDED, UserStatus.SUSPENDED)]
    [InlineData(UserStatus.DELETED, null)]
    public void Status_guardado_na_exclusao(UserStatus status, UserStatus? expected)
    {
        Assert.Equal(expected, AccountStatusRule.StatusToKeepOnDelete(status));
    }

    // ADR-26: a restauração volta para o status_before_delete; só ACTIVE ou SUSPENDED são válidos.
    [Theory]
    [InlineData(UserStatus.ACTIVE, UserStatus.ACTIVE)]
    [InlineData(UserStatus.SUSPENDED, UserStatus.SUSPENDED)]
    public void Restauracao_volta_ao_status_guardado(UserStatus before, UserStatus expected)
    {
        Assert.Equal(expected, AccountStatusRule.RestoreTarget(before));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(UserStatus.LOCKED)]
    [InlineData(UserStatus.DELETED)]
    public void Restauracao_recusa_status_guardado_invalido(UserStatus? before)
    {
        Assert.Throws<InvalidOperationException>(() => AccountStatusRule.RestoreTarget(before));
    }

    [Fact]
    public void Status_fora_do_enum_e_recusado()
    {
        var unknown = (UserStatus)99;
        Assert.Throws<ArgumentOutOfRangeException>(() => AccountStatusRule.LoginAttempt(unknown));
        Assert.Throws<ArgumentOutOfRangeException>(() => AccountStatusRule.CanUseSession(unknown));
        Assert.Throws<ArgumentOutOfRangeException>(() => AccountStatusRule.StatusToKeepOnDelete(unknown));
    }

    // A versão em expressão vira SQL com os literais de texto do check ck_user_account_status (sem banco: ToQueryString).
    [Fact]
    public void Filtros_traduzem_para_SQL_com_os_status_em_texto()
    {
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseNpgsql("Host=localhost;Database=c1_sem_conexao;Username=x;Password=x")
            .Options;
        using var db = new IdentityDbContext(options);

        var listing = db.UserAccounts.Where(AccountStatusRule.AppearsInListingFilter()).ToQueryString();
        Assert.Contains("'ACTIVE'", listing);
        Assert.Contains("'LOCKED'", listing);
        Assert.Contains("'SUSPENDED'", listing);
        Assert.DoesNotContain("'DELETED'", listing);

        var reset = db.UserAccounts.Where(AccountStatusRule.CanBeReactivatedFilter(ReactivationPath.PasswordReset)).ToQueryString();
        Assert.Contains("'ACTIVE'", reset);
        Assert.Contains("'LOCKED'", reset);
        Assert.DoesNotContain("'SUSPENDED'", reset);
        Assert.DoesNotContain("'DELETED'", reset);
    }

    private static bool Eval(System.Linq.Expressions.Expression<Func<UserAccount, bool>> filter, UserStatus status) =>
        filter.Compile()(new UserAccount { Status = status });
}
