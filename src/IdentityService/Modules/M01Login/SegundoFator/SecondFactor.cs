using System.Security.Cryptography;
using System.Text.Json;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M01Login.SegundoFator;

/// <summary>
/// O que o login (<see cref="SecondFactorLogin"/>) e a gestão (<see cref="SecondFactorManagement"/>) têm em comum: ler o
/// pedido com a cota por origem, aceitar ou contar um código, ativar e trocar códigos (ADR-27 §2.6). O que mexe na conta exige
/// a conta travada na transação de quem chama.
/// </summary>
public sealed class SecondFactor(
    IdentityDbContext dbContext,
    MfaTokenStore tokens,
    ISecretProtector protector,
    IAuditLog auditLog,
    IAuthContext authContext,
    TimeProvider timeProvider,
    ILogger<SecondFactor> logger)
{
    // %20 no espaço, e não +, que há aplicativo que mostra como está.
    private static readonly string Issuer = Uri.EscapeDataString(PortalName.Value);

    private const string Place = "mfa";

    /// <summary>
    /// Corpo estrito, só com textos, e depois dele a cota por origem, uma só para todas as rotas do segundo fator. Sem
    /// <paramref name="required"/>, todas as chaves são obrigatórias.
    /// </summary>
    public async Task<JsonElement> ReadAsync(HttpContext httpContext, HashSet<string> keys, string[]? required = null)
    {
        var body = await StrictJson.ReadObjectAsync(httpContext.Request, keys, required);
        foreach (var property in body.EnumerateObject())
        {
            StrictJson.ReadString(body, property.Name);
        }

        return await tokens.TryRequestAsync(authContext.IpAddress)
            ? body
            : throw new ApiErrorException("ERR-REQ-005", "Limite de pedidos excedido");
    }

    public static void NoStore(HttpContext httpContext)
    {
        httpContext.Response.Headers.CacheControl = "no-store";
        httpContext.Response.Headers.Pragma = "no-cache";
    }

    /// <summary>Segredo TOTP novo, já cifrado para a conta.</summary>
    public byte[] NewSecret(Guid userId) => protector.Protect(RandomNumberGenerator.GetBytes(20), userId);

    /// <summary>Resposta do <c>enroll</c>: o segredo pendente, para digitar e para o QR.</summary>
    public IResult Enrollment(UserAccount user, byte[] secretEnc)
    {
        var base32 = Totp.ToBase32(Unprotect(secretEnc, user.Id));
        return Results.Ok(new
        {
            secret_base32 = base32,
            otpauth_uri = $"otpauth://totp/{Issuer}:{Uri.EscapeDataString(user.Email)}" +
                          $"?secret={base32}&issuer={Issuer}&algorithm=SHA1&digits=6&period={Totp.StepSeconds}"
        });
    }

    /// <summary>
    /// Código do segundo fator ativo, do aparelho ou de recuperação: gasta-o, por atualização condicional no banco, e diz qual
    /// serviu; nada, se está errado ou já foi usado. No teto de códigos errados, só o de recuperação passa; o certo zera a conta deles.
    /// </summary>
    public async Task<string?> AcceptAsync(UserAccount user, string code, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        string used;
        int spent;
        if (RecoveryCodes.Hash(code) is { } hash)
        {
            used = "recovery_code";
            spent = await dbContext.RecoveryCodes
                .Where(r => r.UserId == user.Id && r.CodeHash == hash && r.UsedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.UsedAt, now), cancellationToken);
        }
        else
        {
            await EnsureTotpAllowedAsync(user);
            used = "totp";
            spent = Totp.Match(Unprotect(user.TotpSecretEnc!, user.Id), code, now, user.LastTotpStep) is { } step
                ? await dbContext.UserAccounts
                    .Where(u => u.Id == user.Id && u.LastTotpStep < step)
                    .ExecuteUpdateAsync(s => s.SetProperty(u => u.LastTotpStep, step), cancellationToken)
                : 0;
        }

        if (spent != 1)
        {
            return null;
        }

        await tokens.ForgetWrongCodesAsync(user.Id);
        return used;
    }

    /// <summary>Código do aparelho que está sendo cadastrado: só TOTP do segredo pendente, que nunca foi usado.</summary>
    public async Task<long?> MatchPendingAsync(UserAccount user, byte[] secretEnc, string code)
    {
        await EnsureTotpAllowedAsync(user);
        return Totp.Match(Unprotect(secretEnc, user.Id), code, timeProvider.GetUtcNow(), lastStep: 0);
    }

    /// <summary>
    /// Antes de conferir o código, para a resposta não dizer se ele estava certo. A trava da conta, que quem chama tem, faz os
    /// pedidos simultâneos verem a contagem um do outro.
    /// </summary>
    private async Task EnsureTotpAllowedAsync(UserAccount user)
    {
        if (await tokens.IsTotpBlockedAsync(user.Id))
        {
            throw new ApiErrorException("ERR-REQ-005", "Limite de pedidos excedido");
        }
    }

    /// <summary>
    /// Liga o segundo fator com este segredo, ou troca o que havia, e devolve os códigos de recuperação novos.
    /// <paramref name="step"/>, do código que confirmou o aparelho, não vale de novo. O cadastro pendente de uma sessão, seja
    /// este ou outro, acaba aqui.
    /// </summary>
    public async Task<string[]> EnableAsync(UserAccount user, byte[] secretEnc, long step, Guid? actorUserId, CancellationToken cancellationToken)
    {
        await tokens.DeleteDeviceAsync(user.Id);
        await tokens.ForgetWrongCodesAsync(user.Id);
        auditLog.Append(user.MfaEnabledAt == null ? AuditEventType.MFA_ENABLED : AuditEventType.MFA_DEVICE_CHANGED, user.Id, actorUserId, null, null);
        user.TotpSecretEnc = secretEnc;
        user.MfaEnabledAt = timeProvider.GetUtcNow();
        user.LastTotpStep = step;
        return await ReplaceRecoveryCodesAsync(user, cancellationToken);
    }

    public async Task<string[]> ReplaceRecoveryCodesAsync(UserAccount user, CancellationToken cancellationToken)
    {
        await dbContext.RecoveryCodes.Where(r => r.UserId == user.Id).ExecuteDeleteAsync(cancellationToken);
        var codes = RecoveryCodes.Generate();
        dbContext.RecoveryCodes.AddRange(codes.Select(c => new RecoveryCode { UserId = user.Id, CodeHash = RecoveryCodes.Hash(c)! }));
        return codes;
    }

    /// <summary>
    /// Conta o código errado e grava a recusa: uma falha de login a cada 5 códigos errados da conta, do mesmo token ou não, no
    /// login ou na gestão. Esgotar um token sempre conta, e parar no quarto código para pedir outro token não escapa.
    /// </summary>
    public async Task<ApiErrorException> RejectCodeAsync(UserAccount user)
    {
        var wrong = await tokens.CountWrongCodeAsync(user.Id);
        if (wrong % MfaTokenStore.MaxAttempts == 0)
        {
            CredentialCheck.CountFailure(user, authContext.IpAddress, timeProvider.GetUtcNow(), auditLog, Place);
        }
        else
        {
            CredentialCheck.AuditFailure(user.Id, auditLog, Place);
        }

        await SaveAsync();
        return Invalid();
    }

    /// <summary>Recusa sem conferir o código: audita, sem contar.</summary>
    public async Task<ApiErrorException> RejectAsync(Guid userId)
    {
        CredentialCheck.AuditFailure(userId, auditLog, Place);
        await SaveAsync();
        return Invalid();
    }

    /// <summary>
    /// A conta pode seguir no segundo fator, neste instante e desta origem: a trava e o bloqueio valem para o código como valem
    /// para a senha.
    /// </summary>
    public bool CanProceed(UserAccount user) =>
        AccountStatusRule.LoginAttempt(user.Status) == LoginAttemptTreatment.Proceed &&
        !LoginThrottle.IsBlocked(user, authContext.IpAddress, timeProvider.GetUtcNow(), logger);

    /// <summary>Grava a recusa mesmo que o cliente desista: senão ele escaparia da falha cortando a conexão.</summary>
    private async Task SaveAsync()
    {
        await dbContext.SaveChangesAsync(CancellationToken.None);
        await dbContext.Database.CurrentTransaction!.CommitAsync(CancellationToken.None);
    }

    public static ApiErrorException Invalid() => new("ERR-AUTH-012", "Segundo fator inválido ou expirado");

    /// <summary>A falha vira 503. O log diz a causa, que a resposta não diz, sem conta nem valor.</summary>
    private byte[] Unprotect(byte[] secretEnc, Guid userId)
    {
        try
        {
            return protector.Unprotect(secretEnc, userId);
        }
        catch (CryptographicException)
        {
            logger.LogError("Segundo fator: falha ao decifrar o segredo da conta. Confira se {Variable} é a chave usada no cadastro.", AesGcmSecretProtector.KeyVariable);
            throw;
        }
    }
}
