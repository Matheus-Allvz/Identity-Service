namespace IdentityService.Modules.M11Esquema.Persistence.Entities;

/// <summary>Código de recuperação do segundo fator (ADR-27 §2.6): só o SHA-256 do código, usado uma vez.</summary>
public class RecoveryCode
{
    public Guid UserId { get; set; }
    public string CodeHash { get; set; } = string.Empty;
    public DateTimeOffset? UsedAt { get; set; }
}
