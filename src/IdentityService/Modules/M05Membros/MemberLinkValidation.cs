using System.Text.Json;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M05Membros;

/// <summary>
/// Leitura estrita do JSON de vínculo (EP-07) e checagens de papéis (RN-72 a RN-74),
/// compartilhadas com o cadastro de usuário (EP-15). Código movido do AddMemberEndpoint, sem mudar comportamento.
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
        request.EnableBuffering();
        using var reader = new StreamReader(request.Body, leaveOpen: true);
        var jsonText = await reader.ReadToEndAsync();
        request.Body.Position = 0;

        if (string.IsNullOrWhiteSpace(jsonText))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(jsonText);
        }
        catch (JsonException)
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prop in root.EnumerateObject())
        {
            if (!seenKeys.Add(prop.Name))
            {
                throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
            }

            if (!AllowedKeys.Contains(prop.Name))
            {
                throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
            }

            if (prop.Value.ValueKind == JsonValueKind.Null)
            {
                throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
            }

            if (prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString()!.Contains('\0'))
            {
                throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
            }
        }

        if (seenKeys.Count != 4)
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        // Layer 3 (b): Structural format checks
        var userIdProp = root.GetProperty("user_id");
        if (userIdProp.ValueKind != JsonValueKind.String || !Guid.TryParseExact(userIdProp.GetString()!, "D", out var userId))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        var isOwnerProp = root.GetProperty("is_owner");
        if (isOwnerProp.ValueKind != JsonValueKind.True && isOwnerProp.ValueKind != JsonValueKind.False)
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }
        var isOwner = isOwnerProp.GetBoolean();

        var canViewGroupProp = root.GetProperty("can_view_group");
        if (canViewGroupProp.ValueKind != JsonValueKind.True && canViewGroupProp.ValueKind != JsonValueKind.False)
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }
        var canViewGroup = canViewGroupProp.GetBoolean();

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

        return (userId, isOwner, canViewGroup, roleIds);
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
