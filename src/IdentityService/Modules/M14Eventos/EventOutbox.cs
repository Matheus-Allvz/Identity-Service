using System.Text.Json;
using System.Text.Json.Serialization;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Telemetry;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Modules.M14Eventos.Interface;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace IdentityService.Modules.M14Eventos;

public class EventOutbox : IEventOutbox
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly JsonSerializerOptions PayloadOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    private readonly IdentityDbContext _dbContext;
    private readonly IAuthContext _authContext;
    private readonly ISigningKey _signingKey;
    private readonly TimeProvider _timeProvider;
    private readonly TelemetryState? _telemetryState;
    private readonly UsuarioEventSettings? _usuarioEvent;

    public EventOutbox(
        IdentityDbContext dbContext,
        IAuthContext authContext,
        ISigningKey signingKey,
        TimeProvider timeProvider,
        TelemetryState? telemetryState = null,
        UsuarioEventSettings? usuarioEvent = null)
    {
        _usuarioEvent = usuarioEvent;
        _telemetryState = telemetryState;
        _dbContext = dbContext;
        _authContext = authContext;
        _signingKey = signingKey;
        _timeProvider = timeProvider;
    }

    public Guid EnqueueTenantCreated(TenantCreatedPayload payload)
    {
        var now = _timeProvider.GetUtcNow();
        var eventId = Guid.CreateVersion7(now);

        var payloadDict = new Dictionary<string, object?>
        {
            // camelCase (Padrão Kit de Infraestrutura)
            ["tenantId"] = payload.TenantId.ToString("D"),
            ["groupId"] = payload.GroupId.ToString("D"),
            ["cnpj"] = payload.Cnpj,
            ["legalName"] = payload.LegalName,
            ["branchType"] = payload.BranchType.ToString(),
            ["geoLat"] = payload.GeoLat,
            ["geoLng"] = payload.GeoLng,
            ["status"] = "ACTIVE",
            ["scopes"] = payload.Scopes.Select(s => s.ToString()).ToArray(),
            ["createdAt"] = payload.CreatedAt.ToString("O"),

            // snake_case (Compatibilidade e interoperabilidade transparente)
            ["event_id"] = eventId.ToString("D"),
            ["tenant_id"] = payload.TenantId.ToString("D"),
            ["group_id"] = payload.GroupId.ToString("D"),
            ["legal_name"] = payload.LegalName,
            ["branch_type"] = payload.BranchType.ToString(),
            ["geo_lat"] = payload.GeoLat,
            ["geo_lng"] = payload.GeoLng,
            ["created_at"] = payload.CreatedAt.ToString("O")
        };

        var actingScope = _authContext.ActiveScope?.ToString() ?? "NONE";
        var sortedAllowedTenants = _authContext.AllowedTenants.OrderBy(g => g).ToList();
        var initiatorUserId = _authContext.UserId ?? payload.TenantId;

        return CreateAndAddMessage(
            eventId: eventId,
            topic: "empresa_cadastrada",
            partitionKey: payload.TenantId.ToString("D"),
            payloadDict: payloadDict,
            headerTenantId: payload.TenantId,
            headerGroupId: payload.GroupId,
            initiatorUserId: initiatorUserId,
            headerActorUserId: _authContext.ActorUserId,
            actingScope: actingScope,
            jwsTenantId: payload.TenantId,
            jwsGroupId: payload.GroupId,
            viewMode: _authContext.ViewMode?.ToString() ?? "NONE",
            sortedAllowedTenants: sortedAllowedTenants,
            now: now
        );
    }

    /// <summary>
    /// IF-07.7 do ADR-17 (EV-06): grava na outbox o EV-06 <c>empresa_atualizada</c> com o estado completo do tenant, na
    /// transação corrente (quem chama faz o <c>SaveChanges</c>). Chave da mensagem = <c>tenant_id</c>; cabeçalhos e
    /// <c>context_jws</c> iguais aos do EV-01 (nenhum cabeçalho novo). <paramref name="payload"/> deve vir do banco
    /// (<c>GetTenantStateAsync</c>): <c>updated_at</c> é o valor dele, e <c>occurred_at</c> é o instante desta gravação.
    /// Sem dado de usuário, senha ou token.
    /// </summary>
    public Guid EnqueueTenantState(Modules.M04Tenants.Interface.TenantStatePayload payload)
    {
        var now = _timeProvider.GetUtcNow();
        var eventId = Guid.CreateVersion7(now);

        // Itens de scopes nas duas grafias: {scope, is_active, isActive}.
        var scopes = payload.Scopes
            .Select(s => new Dictionary<string, object?>
            {
                ["scope"] = s.Scope.ToString(),
                ["is_active"] = s.IsActive,
                ["isActive"] = s.IsActive
            })
            .ToArray();

        var payloadDict = new Dictionary<string, object?>
        {
            // camelCase (Padrão Kit de Infraestrutura)
            ["tenantId"] = payload.TenantId.ToString("D"),
            ["groupId"] = payload.GroupId.ToString("D"),
            ["cnpj"] = payload.Cnpj,
            ["legalName"] = payload.LegalName,
            ["branchType"] = payload.BranchType.ToString(),
            ["geoLat"] = payload.GeoLat,
            ["geoLng"] = payload.GeoLng,
            ["status"] = payload.Status.ToString(),
            ["scopes"] = scopes,
            ["updatedAt"] = payload.UpdatedAt.ToString("O"),
            ["occurredAt"] = now.ToString("O"),
            ["schemaVersion"] = 1,

            // snake_case (Compatibilidade e interoperabilidade transparente)
            ["event_id"] = eventId.ToString("D"),
            ["tenant_id"] = payload.TenantId.ToString("D"),
            ["group_id"] = payload.GroupId.ToString("D"),
            ["legal_name"] = payload.LegalName,
            ["branch_type"] = payload.BranchType.ToString(),
            ["geo_lat"] = payload.GeoLat,
            ["geo_lng"] = payload.GeoLng,
            ["updated_at"] = payload.UpdatedAt.ToString("O"),
            ["occurred_at"] = now.ToString("O"),
            ["schema_version"] = 1
        };

        var actingScope = _authContext.ActiveScope?.ToString() ?? "NONE";
        var sortedAllowedTenants = _authContext.AllowedTenants.OrderBy(g => g).ToList();
        var initiatorUserId = _authContext.UserId ?? payload.TenantId;

        return CreateAndAddMessage(
            eventId: eventId,
            topic: "empresa_atualizada",
            partitionKey: payload.TenantId.ToString("D"),
            payloadDict: payloadDict,
            headerTenantId: payload.TenantId,
            headerGroupId: payload.GroupId,
            initiatorUserId: initiatorUserId,
            headerActorUserId: _authContext.ActorUserId,
            actingScope: actingScope,
            jwsTenantId: payload.TenantId,
            jwsGroupId: payload.GroupId,
            viewMode: _authContext.ViewMode?.ToString() ?? "NONE",
            sortedAllowedTenants: sortedAllowedTenants,
            now: now
        );
    }

    public Guid? EnqueueUserUpdated(Guid userId, string status, string change)
    {
        // C12: interruptor desligado (ou ausente) = nada é gravado.
        if (_usuarioEvent is not { Enabled: true })
        {
            return null;
        }

        var now = _timeProvider.GetUtcNow();
        var eventId = Guid.CreateVersion7(now);

        // Sem dado pessoal: nem nome, nem e-mail (ADR-24).
        var payloadDict = new Dictionary<string, object?>
        {
            // camelCase (Padrão Kit de Infraestrutura)
            ["userId"] = userId.ToString("D"),
            ["status"] = status,
            ["change"] = change,
            ["occurredAt"] = now.ToString("O"),
            ["schemaVersion"] = 1,

            // snake_case (Compatibilidade e interoperabilidade transparente)
            ["event_id"] = eventId.ToString("D"),
            ["user_id"] = userId.ToString("D"),
            ["occurred_at"] = now.ToString("O"),
            ["schema_version"] = 1
        };

        return CreateAndAddMessage(
            eventId: eventId,
            topic: "usuario_atualizado",
            partitionKey: userId.ToString("D"),
            payloadDict: payloadDict,
            headerTenantId: _authContext.ActiveTenantId,
            headerGroupId: _authContext.GroupId,
            initiatorUserId: _authContext.UserId ?? userId,
            headerActorUserId: _authContext.ActorUserId,
            actingScope: _authContext.ActiveScope?.ToString() ?? "NONE",
            jwsTenantId: _authContext.ActiveTenantId,
            jwsGroupId: _authContext.GroupId,
            viewMode: _authContext.ViewMode?.ToString() ?? "NONE",
            sortedAllowedTenants: _authContext.AllowedTenants.OrderBy(g => g).ToList(),
            now: now
        );
    }

    public Guid EnqueueUserCreated(Guid userId, Guid tenantId, Guid groupId, Guid createdByUserId, DateTimeOffset createdAt)
    {
        var now = _timeProvider.GetUtcNow();
        var eventId = Guid.CreateVersion7(now);

        var payloadDict = new Dictionary<string, object?>
        {
            // camelCase (Padrão Kit de Infraestrutura)
            ["userId"] = userId.ToString("D"),
            ["tenantId"] = tenantId.ToString("D"),
            ["groupId"] = groupId.ToString("D"),
            ["createdByUserId"] = createdByUserId.ToString("D"),
            ["createdAt"] = createdAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"),

            // snake_case (Compatibilidade e interoperabilidade transparente)
            ["event_id"] = eventId.ToString("D"),
            ["user_id"] = userId.ToString("D"),
            ["tenant_id"] = tenantId.ToString("D"),
            ["group_id"] = groupId.ToString("D"),
            ["created_by_user_id"] = createdByUserId.ToString("D"),
            ["created_at"] = createdAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ")
        };

        var actingScope = _authContext.ActiveScope?.ToString() ?? "NONE";
        var sortedAllowedTenants = _authContext.AllowedTenants.OrderBy(g => g).ToList();

        return CreateAndAddMessage(
            eventId: eventId,
            topic: "usuario_cadastrado",
            partitionKey: userId.ToString("D"),
            payloadDict: payloadDict,
            headerTenantId: tenantId,
            headerGroupId: groupId,
            initiatorUserId: _authContext.UserId ?? createdByUserId,
            headerActorUserId: _authContext.ActorUserId,
            actingScope: actingScope,
            jwsTenantId: tenantId,
            jwsGroupId: groupId,
            viewMode: _authContext.ViewMode?.ToString() ?? "NONE",
            sortedAllowedTenants: sortedAllowedTenants,
            now: now
        );
    }

    public Guid EnqueueTenantBlocked(TenantBlockedPayload payload)
    {
        var now = _timeProvider.GetUtcNow();
        var eventId = Guid.CreateVersion7(now);

        var payloadDict = new Dictionary<string, object?>
        {
            // camelCase (Padrão Kit de Infraestrutura)
            ["tenantId"] = payload.TenantId.ToString("D"),
            ["groupId"] = payload.GroupId.ToString("D"),
            ["cnpj"] = payload.Cnpj,
            ["status"] = "SUSPENDED",
            ["reason"] = payload.Reason,
            ["blockedByUserId"] = payload.BlockedByUserId.ToString("D"),
            ["blockedAt"] = payload.BlockedAt.ToString("O"),

            // snake_case (Compatibilidade e interoperabilidade transparente)
            ["event_id"] = eventId.ToString("D"),
            ["tenant_id"] = payload.TenantId.ToString("D"),
            ["group_id"] = payload.GroupId.ToString("D"),
            ["blocked_by_user_id"] = payload.BlockedByUserId.ToString("D"),
            ["blocked_at"] = payload.BlockedAt.ToString("O")
        };

        var actingScope = _authContext.ActiveScope?.ToString() ?? "NONE";
        var sortedAllowedTenants = _authContext.AllowedTenants.OrderBy(g => g).ToList();
        var initiatorUserId = _authContext.UserId ?? payload.BlockedByUserId;

        return CreateAndAddMessage(
            eventId: eventId,
            topic: "tenant_bloqueado",
            partitionKey: payload.TenantId.ToString("D"),
            payloadDict: payloadDict,
            headerTenantId: payload.TenantId,
            headerGroupId: payload.GroupId,
            initiatorUserId: initiatorUserId,
            headerActorUserId: _authContext.ActorUserId,
            actingScope: actingScope,
            jwsTenantId: payload.TenantId,
            jwsGroupId: payload.GroupId,
            viewMode: _authContext.ViewMode?.ToString() ?? "NONE",
            sortedAllowedTenants: sortedAllowedTenants,
            now: now
        );
    }

    public Guid EnqueueUserLocked(Guid userId, DateTimeOffset lockedUntil, DateTimeOffset blockedAt)
    {
        var now = _timeProvider.GetUtcNow();
        var eventId = Guid.CreateVersion7(now);

        var payloadDict = new Dictionary<string, object?>
        {
            // camelCase (Padrão Kit de Infraestrutura)
            ["userId"] = userId.ToString("D"),
            ["status"] = "LOCKED",
            ["lockedUntil"] = lockedUntil.ToString("O"),
            ["reason"] = "Excesso de tentativas consecutivas de login com palavra-passe incorreta",
            ["blockedAt"] = blockedAt.ToString("O"),

            // snake_case (Compatibilidade e interoperabilidade transparente)
            ["event_id"] = eventId.ToString("D"),
            ["user_id"] = userId.ToString("D"),
            ["locked_until"] = lockedUntil.ToString("O"),
            ["blocked_at"] = blockedAt.ToString("O")
        };

        return CreateAndAddMessage(
            eventId: eventId,
            topic: "usuario_bloqueado",
            partitionKey: userId.ToString("D"),
            payloadDict: payloadDict,
            headerTenantId: null,
            headerGroupId: null,
            initiatorUserId: userId,
            headerActorUserId: null,
            actingScope: "NONE",
            jwsTenantId: null,
            jwsGroupId: null,
            viewMode: "NONE",
            sortedAllowedTenants: Array.Empty<Guid>(),
            now: now
        );
    }

    public Guid EnqueueUserSuspended(Guid userId, string reason, DateTimeOffset blockedAt)
    {
        var now = _timeProvider.GetUtcNow();
        var eventId = Guid.CreateVersion7(now);

        var payloadDict = new Dictionary<string, object?>
        {
            // camelCase (Padrão Kit de Infraestrutura)
            ["userId"] = userId.ToString("D"),
            ["status"] = "SUSPENDED",
            ["lockedUntil"] = null,
            ["reason"] = reason,
            ["blockedAt"] = blockedAt.ToString("O"),

            // snake_case (Compatibilidade e interoperabilidade transparente)
            ["event_id"] = eventId.ToString("D"),
            ["user_id"] = userId.ToString("D"),
            ["locked_until"] = null,
            ["blocked_at"] = blockedAt.ToString("O")
        };

        var actingScope = _authContext.ActiveScope?.ToString() ?? "NONE";
        var sortedAllowedTenants = _authContext.AllowedTenants.OrderBy(g => g).ToList();
        var initiatorUserId = _authContext.UserId ?? userId;
        var actorUserId = _authContext.ActorUserId;

        return CreateAndAddMessage(
            eventId: eventId,
            topic: "usuario_bloqueado",
            partitionKey: userId.ToString("D"),
            payloadDict: payloadDict,
            headerTenantId: _authContext.ActiveTenantId,
            headerGroupId: _authContext.GroupId,
            initiatorUserId: initiatorUserId,
            headerActorUserId: actorUserId,
            actingScope: actingScope,
            jwsTenantId: _authContext.ActiveTenantId,
            jwsGroupId: _authContext.GroupId,
            viewMode: _authContext.ViewMode?.ToString() ?? "NONE",
            sortedAllowedTenants: sortedAllowedTenants,
            now: now
        );
    }

    public Guid EnqueueSessionCompromised(SessionCompromisedPayload payload, FamilyContext family)
    {
        var now = _timeProvider.GetUtcNow();
        var eventId = Guid.CreateVersion7(now);

        var payloadDict = new Dictionary<string, object?>
        {
            // camelCase (Padrão Kit de Infraestrutura)
            ["userId"] = payload.UserId.ToString("D"),
            ["familyId"] = payload.FamilyId.ToString("D"),
            ["reusedRefreshTokenId"] = payload.ReusedRefreshTokenId.ToString("D"),
            ["ipAddress"] = payload.IpAddress,
            ["detectedAt"] = payload.DetectedAt.ToString("O"),

            // snake_case (Compatibilidade e interoperabilidade transparente)
            ["event_id"] = eventId.ToString("D"),
            ["user_id"] = payload.UserId.ToString("D"),
            ["family_id"] = payload.FamilyId.ToString("D"),
            ["reused_refresh_token_id"] = payload.ReusedRefreshTokenId.ToString("D"),
            ["ip_address"] = payload.IpAddress,
            ["detected_at"] = payload.DetectedAt.ToString("O")
        };

        var actingScope = family.ActiveScope?.ToString() ?? "NONE";
        var sortedAllowedTenants = family.AllowedTenants.OrderBy(g => g).ToList();

        return CreateAndAddMessage(
            eventId: eventId,
            topic: "sessao_comprometida",
            partitionKey: payload.UserId.ToString("D"),
            payloadDict: payloadDict,
            headerTenantId: family.ActiveTenantId,
            headerGroupId: family.GroupId,
            initiatorUserId: family.UserId,
            headerActorUserId: null,
            actingScope: actingScope,
            jwsTenantId: family.ActiveTenantId,
            jwsGroupId: family.GroupId,
            viewMode: family.ViewMode.ToString(),
            sortedAllowedTenants: sortedAllowedTenants,
            now: now
        );
    }

    private string? CurrentTraceparent()
    {
        // ADR-14: só com a exportação OTLP ativa (o hosting cria Activity por pedido mesmo sem OpenTelemetry).
        if (_telemetryState is not { OtlpActive: true })
        {
            return null;
        }

        try
        {
            var activity = System.Diagnostics.Activity.Current;
            if (activity is { IdFormat: System.Diagnostics.ActivityIdFormat.W3C } && !string.IsNullOrEmpty(activity.Id))
            {
                return activity.Id;
            }
        }
        catch
        {
            // RN-NEW09.5: nunca impede a gravação do evento.
        }

        return null;
    }

    private Guid CreateAndAddMessage(
        Guid eventId,
        string topic,
        string partitionKey,
        Dictionary<string, object?> payloadDict,
        Guid? headerTenantId,
        Guid? headerGroupId,
        Guid initiatorUserId,
        Guid? headerActorUserId,
        string actingScope,
        Guid? jwsTenantId,
        Guid? jwsGroupId,
        string viewMode,
        IReadOnlyList<Guid> sortedAllowedTenants,
        DateTimeOffset now)
    {
        var correlationId = (_authContext.CorrelationId != Guid.Empty
            ? _authContext.CorrelationId
            : eventId).ToString("D");

        var iat = now.ToUnixTimeSeconds();
        var exp = iat + 300;

        var jwsClaims = new Dictionary<string, object?>
        {
            ["event_id"] = eventId.ToString("D"),
            ["tenant_id"] = jwsTenantId?.ToString("D"),
            ["group_id"] = jwsGroupId?.ToString("D"),
            ["initiator_user_id"] = initiatorUserId.ToString("D"),
            ["actor_user_id"] = headerActorUserId?.ToString("D"),
            ["acting_scope"] = actingScope,
            ["view_mode"] = viewMode,
            ["allowed_tenants"] = sortedAllowedTenants.Select(t => t.ToString("D")).ToArray(),
            ["correlation_id"] = correlationId,
            ["iat"] = iat,
            ["exp"] = exp
        };

        string contextJws;
        try
        {
            var key = _signingKey.SigningKey;
            var credentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256);
            var jwsPayloadJson = JsonSerializer.Serialize(jwsClaims, JsonOptions);
            var handler = new JsonWebTokenHandler();
            contextJws = handler.CreateToken(jwsPayloadJson, credentials);
        }
        catch (Exception ex)
        {
            throw new ApiErrorException("ERR-SYS-002", "Falha ao assinar context_jws", ex);
        }

        var headers = new Dictionary<string, string>
        {
            ["event_id"] = eventId.ToString("D")
        };

        if (headerTenantId.HasValue)
        {
            headers["tenant_id"] = headerTenantId.Value.ToString("D");
        }

        if (headerGroupId.HasValue)
        {
            headers["group_id"] = headerGroupId.Value.ToString("D");
        }

        headers["initiator_user_id"] = initiatorUserId.ToString("D");

        if (headerActorUserId.HasValue)
        {
            headers["actor_user_id"] = headerActorUserId.Value.ToString("D");
        }

        headers["acting_scope"] = actingScope;
        headers["correlation_id"] = correlationId;
        headers["context_jws"] = contextJws;

        // NEW-09 (D-30): traceparent W3C do trace ativo, só quando existe; ausente caso contrário (nunca vazio).
        var traceparent = CurrentTraceparent();
        if (traceparent is not null)
        {
            headers["traceparent"] = traceparent;
        }

        // Envelope Híbrido:
        // 1. Envelope padrão do Kit de Infraestrutura (camelCase):
        var envelope = new Dictionary<string, object?>
        {
            ["eventId"] = eventId.ToString("D"),
            ["eventType"] = topic,
            ["eventVersion"] = "1.0",
            ["timestamp"] = now.ToString("O"),
            ["source"] = "identity-service",
            ["correlationId"] = correlationId,
            ["aggregateId"] = partitionKey,
            ["payload"] = payloadDict
        };

        // 2. Mesclar propriedades do payload na raiz para compatibilidade transparente total:
        foreach (var kvp in payloadDict)
        {
            if (!envelope.ContainsKey(kvp.Key))
            {
                envelope[kvp.Key] = kvp.Value;
            }
        }

        var message = new OutboxMessage
        {
            Id = eventId,
            Topic = topic,
            PartitionKey = partitionKey,
            Headers = JsonSerializer.Serialize(headers),
            Payload = JsonSerializer.Serialize(envelope, PayloadOptions),
            Status = OutboxStatus.PENDING,
            RetryCount = 0,
            CreatedAt = now,
            ProcessedAt = null
        };

        _dbContext.OutboxMessages.Add(message);
        return eventId;
    }
}
