using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M00Transversal.Telemetry;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M05Membros;

/// <summary>
/// Proteções de "último" no tenant e trava de concorrência (TDD §4.6.3, RT-4). Uso numa mutação de membro (EP-28, EP-29,
/// EP-32, EP-38): abrir a transação, <see cref="LockTenantAsync"/>, então <see cref="EnsureTenantKeepsAdminAsync"/> e/ou
/// <see cref="EnsureTenantKeepsOwnerAsync"/>, e só depois gravar. Sem grant nem DDL: trava consultiva do PostgreSQL.
/// </summary>
public static class MemberProtection
{
    // Espaço de chaves das travas por tenant: forma (int, int) do pg_advisory_xact_lock, separada das chaves bigint
    // fixas do serviço (bootstrap, grupo econômico, migração, carga de empresas, plataforma).
    internal const int TenantLockNamespace = 0x1D3A7105;

    /// <summary>
    /// Trava de transação por tenant: serializa as mutações de membro do mesmo tenant até o fim da transação; tenants
    /// diferentes não se bloqueiam (salvo colisão rara da chave, que só serializa a mais). Exige transação aberta.
    /// </summary>
    public static async Task LockTenantAsync(IdentityDbContext db, Guid tenantId, CancellationToken cancellationToken)
    {
        RequireTransaction(db);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0}, {1})",
            [TenantLockNamespace, TenantLockKey(tenantId)], cancellationToken);
    }

    /// <summary>Chave estável derivada do <c>tenant_id</c> (XOR das quatro palavras de 32 bits do UUID).</summary>
    public static int TenantLockKey(Guid tenantId)
    {
        Span<byte> bytes = stackalloc byte[16];
        tenantId.TryWriteBytes(bytes, bigEndian: true, out _);
        var key = 0;
        for (var i = 0; i < 16; i += 4)
            key ^= System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(bytes[i..]);
        return key;
    }

    /// <summary>
    /// Administradores do tenant: vínculo <c>ACTIVE</c>, usuário <c>ACTIVE</c> ou <c>LOCKED</c>, com ao menos um papel de
    /// escopo <c>TENANT_ADMIN</c>.
    /// </summary>
    public static Task<int> CountTenantAdminsAsync(IdentityDbContext db, Guid tenantId, CancellationToken cancellationToken) =>
        TenantAdmins(db, tenantId).CountAsync(cancellationToken);

    /// <summary>Se o vínculo conta hoje como administrador do tenant.</summary>
    public static Task<bool> IsTenantAdminAsync(IdentityDbContext db, Guid tenantId, Guid memberId, CancellationToken cancellationToken) =>
        TenantAdmins(db, tenantId).AnyAsync(m => m.Id == memberId, cancellationToken);

    /// <summary>Donos do tenant: vínculos com <c>is_owner = true</c>.</summary>
    public static Task<int> CountOwnersAsync(IdentityDbContext db, Guid tenantId, CancellationToken cancellationToken) =>
        db.TenantMembers.AsNoTracking().CountAsync(m => m.TenantId == tenantId && m.IsOwner, cancellationToken);

    /// <summary>
    /// Recusa (<c>409 ERR-CTX-009</c>) a mudança que deixaria o tenant com zero administradores: o vínculo
    /// <paramref name="memberId"/> é administrador hoje e deixa de ser (<paramref name="remainsAdmin"/> falso: troca sem
    /// papel administrativo, suspensão do vínculo, remoção). Tenant que já está sem administrador não bloqueia nada.
    /// Chamar depois de <see cref="LockTenantAsync"/>.
    /// </summary>
    public static async Task EnsureTenantKeepsAdminAsync(IdentityDbContext db, Guid tenantId, Guid memberId, bool remainsAdmin,
        CancellationToken cancellationToken)
    {
        RequireTransaction(db);
        if (remainsAdmin || !await IsTenantAdminAsync(db, tenantId, memberId, cancellationToken))
            return;
        var before = await CountTenantAdminsAsync(db, tenantId, cancellationToken);
        if (LeavesNone(before, before - 1))
            throw Refuse("last_tenant_admin");
    }

    /// <summary>
    /// Recusa (<c>409 ERR-CTX-009</c>) tirar o último dono (<c>is_owner</c> true → false). Tenant sem dono hoje não trava
    /// nada. Chamar depois de <see cref="LockTenantAsync"/>.
    /// </summary>
    public static async Task EnsureTenantKeepsOwnerAsync(IdentityDbContext db, Guid tenantId, Guid memberId, bool remainsOwner,
        CancellationToken cancellationToken)
    {
        RequireTransaction(db);
        if (remainsOwner)
            return;
        var isOwner = await db.TenantMembers.AsNoTracking()
            .AnyAsync(m => m.Id == memberId && m.TenantId == tenantId && m.IsOwner, cancellationToken);
        if (!isOwner)
            return;
        var before = await CountOwnersAsync(db, tenantId, cancellationToken);
        if (LeavesNone(before, before - 1))
            throw Refuse("last_tenant_owner");
    }

    /// <summary>A regra "não piora": só recusa quando havia ao menos um e passaria a zero.</summary>
    public static bool LeavesNone(int before, int after) => before > 0 && after <= 0;

    /// <summary>Monta o <c>409 ERR-CTX-009</c> e conta a recusa por regra (T-049, <c>identity.protection_refused</c>).</summary>
    public static ApiErrorException Refuse(string rule)
    {
        IdentityTelemetry.ProtectionRefused(rule);
        return new("ERR-CTX-009", "Operação recusada por regra de proteção da conta ou do tenant");
    }

    internal static void RequireTransaction(IdentityDbContext db)
    {
        // Fora de transação a trava de transação sairia na hora e a contagem não protegeria nada.
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("A proteção de \"último\" exige uma transação aberta.");
    }

    private static IQueryable<M11Esquema.Persistence.Entities.TenantMember> TenantAdmins(IdentityDbContext db, Guid tenantId) =>
        db.TenantMembers.AsNoTracking().Where(m =>
            m.TenantId == tenantId
            && m.Status == EntityStatus.ACTIVE
            && (m.User.Status == UserStatus.ACTIVE || m.User.Status == UserStatus.LOCKED)
            && m.MemberRoles.Any(r => r.Role.Scope == OperationalScope.TENANT_ADMIN));
}
