using IdentityService.Modules.M11Esquema.Persistence.Enums;

namespace IdentityService.Modules.M01Login.Interface;

/// <summary>Resultado da criação de conta (IF-02.2). A senha em claro existe só em memória.</summary>
public sealed record CreatedUserAccount(Guid UserId, string TemporaryPassword, DateTimeOffset TemporaryPasswordExpiresAt);

/// <summary>Senha gerada, em claro só em memória, e o hash a gravar.</summary>
public sealed record GeneratedPassword(string Password, string Hash);

public enum ReissueOutcome
{
    Ok,
    NotPending,
    Suspended,
    NotFound
}

/// <summary>Resultado da reemissão (IF-02.3). Senha e validade só vêm preenchidas em <see cref="ReissueOutcome.Ok"/>.</summary>
public sealed record ReissueResult(ReissueOutcome Outcome, string? TemporaryPassword, DateTimeOffset? TemporaryPasswordExpiresAt);

/// <summary>M-01 é o único escritor de user_account (ADR-10).</summary>
public interface IUserAccountProvisioner
{
    /// <summary>
    /// IF-02.2: adiciona um user_account ao contexto da transação do chamador, sem gravar nem fazer commit.
    /// E-mail já normalizado e nome já aparado. <paramref name="credentialMode"/> desconhecido lança <see cref="ArgumentException"/>.
    /// </summary>
    /// <param name="platformRole">Papel de plataforma da conta (EP-54).</param>
    CreatedUserAccount CreateUserAccount(string normalizedEmail, string trimmedName, string credentialMode, PlatformRole platformRole = PlatformRole.NONE);

    /// <summary>Senha temporária nova e o hash dela (Argon2id: calcule antes da transação que segure trava disputada).</summary>
    GeneratedPassword GenerateTemporaryPassword();

    /// <summary>
    /// IF-02.3: reemite a senha temporária por atualização condicional (compare-and-set), na transação do chamador.
    /// Fora de <see cref="ReissueOutcome.Ok"/> nada muda.
    /// </summary>
    Task<ReissueResult> ReissueTemporaryPasswordAsync(Guid userId, GeneratedPassword password, CancellationToken cancellationToken = default);
}
