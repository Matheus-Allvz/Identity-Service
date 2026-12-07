using System.Text.Json;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M05Membros;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace IdentityService.Modules.M04Tenants;

/// <summary>
/// EP-19 (NEW-10): POST /api/v1/economic-groups. Cria um grupo econômico, só para PLATFORM_ADMIN sem impersonation.
/// O M-04 passa a ser o escritor de <c>economic_group</c> (ADR-10). Nenhum evento. A unicidade do nome é verificada no
/// serviço (não há índice único; criar um exigiria migração), sob uma trava consultiva para duas criações simultâneas.
/// </summary>
public static class CreateEconomicGroupEndpoint
{
    // Chave própria da trava consultiva de criação de grupo (distinta das chaves de migração e de bootstrap).
    private const long GroupCreationLockKey = 0x1D3A71_6A0C0001;

    private static readonly HashSet<string> AllowedKeys = new(StringComparer.Ordinal) { "name" };

    public static async Task<IResult> HandleAsync(
        HttpContext httpContext,
        IdentityDbContext dbContext,
        IAuthContext authContext,
        IAuditLog auditLog,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        // JSON estrito: objeto, só "name", texto de 2 a 160 caracteres depois do trim().
        var root = await MemberLinkValidation.ReadStrictObjectAsync(httpContext.Request, AllowedKeys);
        var nameProp = root.GetProperty("name");
        if (nameProp.ValueKind != JsonValueKind.String)
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        var name = nameProp.GetString()!.Trim();
        if (name.Length is < 2 or > 160)
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        // Autorização: token com act é negado primeiro; depois só PLATFORM_ADMIN (SUPPORT_AGENT e NONE dão 403).
        if (authContext.ActorUserId.HasValue || authContext.PlatformRole != PlatformRole.PLATFORM_ADMIN)
        {
            throw new ApiErrorException("ERR-CTX-007", "Violação de isolamento de contexto ou permissão insuficiente");
        }

        var callerId = authContext.UserId!.Value;
        var now = timeProvider.GetUtcNow();
        var groupId = Guid.CreateVersion7(now);

        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        await dbContext.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0})", [GroupCreationLockKey], cancellationToken);

        // Nome repetido, sem diferenciar maiúsculas e depois do trim(): 409.
        var lowered = name.ToLowerInvariant();
        var exists = await dbContext.EconomicGroups
            .AsNoTracking()
            .AnyAsync(g => g.Name.Trim().ToLower() == lowered, cancellationToken);
        if (exists)
        {
            throw new ApiErrorException("ERR-CTX-005", "Conflito de unicidade de registo");
        }

        dbContext.EconomicGroups.Add(new EconomicGroup
        {
            Id = groupId,
            Name = name,
            Status = EntityStatus.ACTIVE,
            CreatedAt = now,
            UpdatedAt = now
        });

        // Auditoria sem dado pessoal: o chamador vai em user_id e actor_user_id fica nulo, como no EP-06.
        auditLog.Append(AuditEventType.TENANT_CREATED, callerId, null, null, groupId, null, new { entity = "economic_group" });

        await dbContext.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        var responsePayload = new
        {
            group_id = groupId.ToString("D"),
            name,
            status = "ACTIVE",
            created_at = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ")
        };

        return Results.Created($"/api/v1/economic-groups/{groupId:D}", responsePayload);
    }
}
