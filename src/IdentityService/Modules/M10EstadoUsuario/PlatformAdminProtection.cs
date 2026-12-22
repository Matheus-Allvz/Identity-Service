using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M10EstadoUsuario;

/// <summary>
/// Proteção do último PLATFORM_ADMIN ativo (TDD §4.6.3, AC-005.17; EP-30, EP-47 e suspensão). Uso: abrir a transação,
/// <see cref="LockPlatformAsync"/>, <see cref="EnsurePlatformKeepsAdminAsync"/>, e só depois gravar.
/// </summary>
public static class PlatformAdminProtection
{
    // Chave fixa da trava das mutações de PLATFORM_ADMIN (mesma família de chaves 0x1D3A71_ do serviço).
    internal const long PlatformLockKey = 0x1D3A71_9A7FAD01;

    /// <summary>Trava de transação com chave fixa: serializa as mutações que podem tirar um PLATFORM_ADMIN. Exige transação.</summary>
    public static async Task LockPlatformAsync(IdentityDbContext db, CancellationToken cancellationToken)
    {
        ProtectionRules.RequireTransaction(db);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0})", [PlatformLockKey], cancellationToken);
    }

    /// <summary>
    /// PLATFORM_ADMIN ativos: <c>platform_role = PLATFORM_ADMIN</c>, status <c>ACTIVE</c> ou <c>LOCKED</c> e senha já definida
    /// (com convite ou troca pendente a conta não entra, então não segura a plataforma).
    /// </summary>
    public static Task<int> CountActivePlatformAdminsAsync(IdentityDbContext db, CancellationToken cancellationToken) =>
        db.UserAccounts.AsNoTracking().CountAsync(u => u.PlatformRole == PlatformRole.PLATFORM_ADMIN
            && !u.MustChangePassword && (u.Status == UserStatus.ACTIVE || u.Status == UserStatus.LOCKED), cancellationToken);

    /// <summary>
    /// Recusa (<c>409 ERR-CTX-009</c>) a mudança que tiraria o último PLATFORM_ADMIN ativo: <paramref name="userId"/> conta
    /// hoje e deixa de contar (<paramref name="remainsActiveAdmin"/> falso: exclusão, anonimização, suspensão). Chamar depois de
    /// <see cref="LockPlatformAsync"/>.
    /// </summary>
    public static async Task EnsurePlatformKeepsAdminAsync(IdentityDbContext db, Guid userId, bool remainsActiveAdmin,
        CancellationToken cancellationToken)
    {
        ProtectionRules.RequireTransaction(db);
        if (remainsActiveAdmin)
            return;
        var counts = await db.UserAccounts.AsNoTracking().AnyAsync(u => u.Id == userId
            && u.PlatformRole == PlatformRole.PLATFORM_ADMIN
            && !u.MustChangePassword && (u.Status == UserStatus.ACTIVE || u.Status == UserStatus.LOCKED), cancellationToken);
        if (!counts)
            return;
        var before = await CountActivePlatformAdminsAsync(db, cancellationToken);
        if (ProtectionRules.LeavesNone(before, before - 1))
            throw ProtectionRules.Refuse("last_platform_admin");
    }
}
