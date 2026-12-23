using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Config;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M01Login.SegundoFator;
using IdentityService.Modules.M02Refresh;
using IdentityService.Modules.M02Refresh.Interface;
using IdentityService.Modules.M11Esquema;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M01Login;

/// <summary>
/// Subcomando <c>recuperar-conta</c> da imagem (ADR-27 §2.6), para quem perdeu o aparelho e os códigos: zera o segundo
/// fator, destrava a conta e revoga as sessões, com auditoria. Com <c>--nova-senha</c>, também põe uma senha temporária,
/// de troca obrigatória, impressa uma vez. Lê a configuração do serviço, menos a <c>MFA_ENCRYPTION_KEY</c>, que pode ser
/// justamente o que se perdeu. Não sobe o servidor, não migra o banco e não reativa conta suspensa ou excluída.
/// </summary>
public static class RecoverAccountCommand
{
    public const string Name = "recuperar-conta";
    private const string NewPasswordOption = "--nova-senha";

    // Na auditoria a ação é do servidor: sem ator, que seria um administrador inventado.
    private const string Origin = "server";

    /// <summary>
    /// Devolve o código de saída: 0 feito; 1 uso errado ou conta não encontrada; 2 falha, e a mensagem diz se o banco mudou.
    /// A senha só vai para <paramref name="output"/>, depois do commit; o resto vai para <paramref name="error"/>.
    /// </summary>
    public static async Task<int> RunAsync(string[] args, IConfiguration configuration, TextWriter output, TextWriter error)
    {
        var newPassword = args.Contains(NewPasswordOption);
        if (args.Where(a => a != NewPasswordOption).ToArray() is not [var rawEmail] || NormalizeEmail(rawEmail) is not { } email)
        {
            error.WriteLine($"uso: {Name} <email> [{NewPasswordOption}]");
            return 1;
        }

        if (string.IsNullOrWhiteSpace(EnvironmentConfigResolver.ResolveRuntimePostgresConnectionString(configuration)) ||
            string.IsNullOrWhiteSpace(EnvironmentConfigResolver.ResolveRedisConnectionString(configuration)))
        {
            error.WriteLine($"{Name}: faltam as variáveis do banco ou do Redis, as mesmas do serviço.");
            return 2;
        }

        Recovered? done = null;
        try
        {
            // Os módulos do serviço, sem provedor de log: a saída é só do comando.
            await using var services = new ServiceCollection()
                .AddSingleton(configuration)
                .AddM00Transversal(configuration)
                .AddM01Login()
                .AddM02Refresh()
                .AddM11Esquema(configuration)
                .BuildServiceProvider();
            await using var scope = services.CreateAsyncScope();
            done = await RecoverAsync(scope.ServiceProvider, email, newPassword);
        }
        catch (Exception ex)
        {
            // Com o trabalho confirmado, só o descarte das conexões falhou: não muda nada. Só o tipo do erro: a mensagem
            // pode trazer valores da configuração.
            if (done == null)
            {
                error.WriteLine($"{Name}: falha ({ex.GetBaseException().GetType().Name}) antes de confirmar: o banco não mudou, a menos que a conexão tenha caído na própria confirmação.");
                error.WriteLine($"{Name}: no Redis, os tokens de acesso e os códigos pendentes da conta podem já ter caído. Confira o banco, o Redis e as variáveis do serviço. Rode de novo.");
                return 2;
            }
        }

        if (done == null)
        {
            error.WriteLine($"{Name}: conta não encontrada ou excluída.");
            return 1;
        }

        if (done.Password != null)
        {
            try
            {
                output.WriteLine(done.Password);
                output.Flush();
            }
            catch (Exception ex)
            {
                error.WriteLine($"{Name}: a senha foi trocada, mas não pôde ser mostrada ({ex.GetType().Name}). Rode de novo para gerar outra.");
                return 2;
            }

            error.WriteLine($"{Name}: a senha temporária acima só aparece agora. Troque-a em POST /api/v1/auth/change-password antes de entrar.");
        }

        error.WriteLine($"{Name}: segundo fator zerado, conta destravada e {done.Sessions} sessão(ões) revogada(s).");
        if (done.Suspended)
        {
            error.WriteLine($"{Name}: a conta continua suspensa; quem a reativa é um administrador.");
        }

        return 0;
    }

    private sealed record Recovered(int Sessions, bool Suspended, string? Password);

    /// <summary>Faz tudo numa transação e a confirma. Nulo, sem mudar nada, se a conta não existe ou está excluída.</summary>
    private static async Task<Recovered?> RecoverAsync(IServiceProvider services, string email, bool newPassword)
    {
        PlatformAdminBootstrapper.ConfigureStartupContext(services);
        var dbContext = services.GetRequiredService<IdentityDbContext>();
        var auditLog = services.GetRequiredService<IAuditLog>();

        await using var tx = await dbContext.Database.BeginTransactionAsync();
        var userId = await dbContext.UserAccounts.Where(u => u.Email == email).Select(u => u.Id).SingleOrDefaultAsync();
        var unlocked = await services.GetRequiredService<IUserAccountLifecycleWriter>().UnlockAsync(userId);
        if (!unlocked.Found)
        {
            return null;
        }

        if (unlocked.Changed)
        {
            auditLog.Append(AuditEventType.USER_UNLOCKED, userId, null, null, new { origin = Origin });
        }

        var user = (await dbContext.LockUserAccountAsync(userId, CancellationToken.None))!;
        await services.GetRequiredService<SecondFactorReset>().ClearAsync(user, null, new { origin = Origin }, CancellationToken.None);

        string? password = null;
        if (newPassword)
        {
            password = services.GetRequiredService<ITemporaryPasswordGenerator>().Generate("TEMPORARY_PASSWORD");
            var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
            user.PasswordHash = services.GetRequiredService<IPasswordHasher>().HashPassword(password);
            user.MustChangePassword = true;
            user.TemporaryPasswordExpiresAt = now + services.GetRequiredService<TemporaryPasswordTtl>().Value;
            user.UpdatedAt = now;
            auditLog.Append(AuditEventType.TEMP_PASSWORD_REISSUED, userId, null, null, new { origin = Origin });
            await services.GetRequiredService<IUserPendingCodes>().DeleteAllAsync(userId);
        }

        var revoked = await services.GetRequiredService<IAccessRevoker>().RevokeAsync(RevocationOperation.UserEverywhere, userId);
        auditLog.Append(AuditEventType.SESSION_REVOKED, userId, null, null, new { scope = "ALL", sessions_revoked = revoked, origin = Origin });
        await dbContext.SaveChangesAsync();
        await tx.CommitAsync();
        return new Recovered(revoked, !AccountStatusRule.CanUseSession(unlocked.Status), password);
    }

    private static string? NormalizeEmail(string raw)
    {
        try
        {
            return CredentialFormat.ValidateEmail(raw).ToLowerInvariant();
        }
        catch (ApiErrorException)
        {
            return null;
        }
    }
}
