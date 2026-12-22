using System.Text.Json;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M05Membros;

/// <summary>
/// Campos do JSON de vínculo (EP-07) e checagens de papéis (RN-72 a RN-74).
/// </summary>
public static class MemberLinkValidation
{
    private static readonly HashSet<string> AllowedKeys = new(StringComparer.Ordinal)
    {
        "user_id",
        "is_owner",
        "can_view_group",
        "role_ids"
    };

    public static async Task<(Guid UserId, bool IsOwner, bool CanViewGroup, List<Guid> RoleIds)>
        ReadAndValidateRequestAsync(HttpRequest request)
    {
        var root = await StrictJson.ReadObjectAsync(request, AllowedKeys);

        // Layer 3 (b): Structural format checks
        var userIdProp = root.GetProperty("user_id");
        if (userIdProp.ValueKind != JsonValueKind.String || !Guid.TryParseExact(userIdProp.GetString()!, "D", out var userId))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        var isOwner = ReadBoolean(root, "is_owner");
        var canViewGroup = ReadBoolean(root, "can_view_group");
        var roleIds = ReadRoleIds(root);

        return (userId, isOwner, canViewGroup, roleIds);
    }

    public static bool ReadBoolean(JsonElement root, string name)
    {
        var prop = root.GetProperty(name);
        if (prop.ValueKind != JsonValueKind.True && prop.ValueKind != JsonValueKind.False)
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        return prop.GetBoolean();
    }

    /// <summary>role_ids: 1 a 10 UUIDs distintos (RN-70).</summary>
    public static List<Guid> ReadRoleIds(JsonElement root)
    {
        var roleIdsProp = root.GetProperty("role_ids");
        if (roleIdsProp.ValueKind != JsonValueKind.Array)
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        var count = roleIdsProp.GetArrayLength();
        if (count is < 1 or > 10)
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        var roleIds = new List<Guid>();
        var seenRoleIds = new HashSet<Guid>();
        foreach (var elem in roleIdsProp.EnumerateArray())
        {
            if (elem.ValueKind != JsonValueKind.String)
            {
                throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
            }
            var str = elem.GetString()!;
            if (str.Contains('\0') || !Guid.TryParseExact(str, "D", out var rId))
            {
                throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
            }
            if (!seenRoleIds.Add(rId))
            {
                throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
            }
            roleIds.Add(rId);
        }

        return roleIds;
    }

    // RN-72: todos os papéis informados existem
    public static async Task<List<Role>> LoadRolesAsync(
        IdentityDbContext dbContext, List<Guid> roleIds, CancellationToken cancellationToken)
    {
        var roles = await dbContext.Roles
            .AsNoTracking()
            .Where(r => roleIds.Contains(r.Id))
            .ToListAsync(cancellationToken);

        if (roles.Count != roleIds.Count)
        {
            throw new ApiErrorException("ERR-CTX-008", "Recurso de domínio não encontrado");
        }

        return roles;
    }

    // RN-73: unicidade de (tenant_id, user_id)
    public static async Task EnsureNotAlreadyMemberAsync(
        IdentityDbContext dbContext, Guid tenantId, Guid userId, CancellationToken cancellationToken)
    {
        var alreadyMember = await dbContext.TenantMembers
            .AsNoTracking()
            .AnyAsync(m => m.TenantId == tenantId && m.UserId == userId, cancellationToken);

        if (alreadyMember)
        {
            throw new ApiErrorException("ERR-CTX-005", "Conflito de unicidade de registo");
        }
    }

    // RN-74: o escopo de cada papel está ativo no tenant
    public static async Task EnsureRoleScopesActiveAsync(
        IdentityDbContext dbContext, Guid tenantId, List<Role> roles, CancellationToken cancellationToken)
    {
        var activeScopes = await dbContext.TenantScopes
            .AsNoTracking()
            .Where(s => s.TenantId == tenantId && s.IsActive)
            .Select(s => s.Scope)
            .ToListAsync(cancellationToken);

        var activeScopesSet = activeScopes.ToHashSet();

        if (roles.Any(r => !activeScopesSet.Contains(r.Scope)))
        {
            throw new ApiErrorException("ERR-CTX-006", "Papel incompatível com os escopos ativos do Tenant");
        }
    }
}
