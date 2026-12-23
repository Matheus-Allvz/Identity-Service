using IdentityService.Modules.M11Esquema.Persistence.Enums;

namespace IdentityService.Modules.M11Esquema.Persistence.Entities;

public class UserAccount
{
    public Guid Id { get; set; }
    public string Email { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public UserStatus Status { get; set; } = UserStatus.ACTIVE;
    public PlatformRole PlatformRole { get; set; } = PlatformRole.NONE;
    /// <summary>Falhas de login somadas, de todas as origens, na última vez em que a contagem mudou.</summary>
    public int FailedLoginAttempts { get; set; }

    /// <summary>Falhas de login recentes, com a origem (IP), e bloqueios de origem, em JSON. Só o <c>LoginThrottle</c> lê e monta; nulo zera tudo.</summary>
    public string? LoginFailures { get; set; }
    public DateTimeOffset? LockedUntil { get; set; }
    public bool MustChangePassword { get; set; }
    public DateTimeOffset? TemporaryPasswordExpiresAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public Guid? DeletedBy { get; set; }
    public DateTimeOffset? AnonymizedAt { get; set; }

    /// <summary>Status a devolver na restauração (só ACTIVE ou SUSPENDED); preenchido se e só se Status = DELETED (ADR-26).</summary>
    public UserStatus? StatusBeforeDelete { get; set; }

    /// <summary>Segredo do segundo fator, cifrado pelo <c>ISecretProtector</c>; preenchido se e só se <see cref="MfaEnabledAt"/> (ADR-27 §2.6).</summary>
    public byte[]? TotpSecretEnc { get; set; }
    public DateTimeOffset? MfaEnabledAt { get; set; }

    /// <summary>Último passo TOTP aceito: um código só vale se o passo dele for maior.</summary>
    public long LastTotpStep { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public ICollection<RefreshToken> RefreshTokens { get; set; } = new List<RefreshToken>();
}
