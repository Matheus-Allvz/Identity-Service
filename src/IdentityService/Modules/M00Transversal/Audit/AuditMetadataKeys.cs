using IdentityService.Modules.M11Esquema.Persistence.Enums;

namespace IdentityService.Modules.M00Transversal.Audit;

/// <summary>
/// Classificação das chaves de <c>metadata</c> da auditoria por tipo (gestão de usuários, TDD §4.5, C10, ADR-25).
/// Cada tipo novo tem a lista fechada das chaves que pode gravar (só elas saem na leitura da auditoria); cada chave é
/// pessoal (está em <see cref="PersonalKeys"/> e é removida por <c>anonymize_user_audit</c>) ou não pessoal.
/// Chave nova num tipo de auditoria exige entrada aqui; o teste de arquitetura falha se faltar.
/// </summary>
public static class AuditMetadataKeys
{
    /// <summary>Lista fechada de chaves pessoais; igual à da função <c>anonymize_user_audit</c> (migração AddUserManagement).</summary>
    public static IReadOnlySet<string> PersonalKeys { get; } =
        Set("email", "name", "old_email", "new_email", "old_name", "new_name", "note");

    /// <summary>Chaves permitidas por tipo, para os 20 tipos novos da gestão de usuários (TDD §4.4 e §4.5).</summary>
    public static IReadOnlyDictionary<AuditEventType, IReadOnlySet<string>> AllowedKeysByType { get; } =
        new Dictionary<AuditEventType, IReadOnlySet<string>>
        {
            [AuditEventType.MEMBER_ROLES_CHANGED] = Set("roles_before", "roles_after", "sessions_revoked"),
            [AuditEventType.MEMBER_REMOVED] = Set("roles_before", "is_owner", "sessions_revoked"),
            [AuditEventType.MEMBER_UPDATED] = Set("before", "after"),
            [AuditEventType.MEMBER_STATUS_CHANGED] = Set("status", "reason"),
            [AuditEventType.USER_DELETED] = Set("reason", "previous_status"),
            [AuditEventType.USER_RESTORED] = Set("restored_status"),
            [AuditEventType.USER_UPDATED] = Set("field", "old_name", "new_name", "old_email", "new_email"),
            [AuditEventType.EMAIL_CHANGE_REQUESTED] = Set("new_email"),
            [AuditEventType.USER_UNLOCKED] = Set(),
            [AuditEventType.SESSION_REVOKED] = Set("session_id", "scope", "sessions_revoked"),
            [AuditEventType.SESSIONS_LISTED] = Set("sessions_count", "scope"),
            [AuditEventType.ROLE_CREATED] = Set(),
            [AuditEventType.ROLE_UPDATED] = Set("before", "after", "members_affected"),
            [AuditEventType.ROLE_DELETED] = Set(),
            [AuditEventType.INVITE_SENT] = Set("resend"),
            [AuditEventType.INVITE_ACCEPTED] = Set(),
            [AuditEventType.ANONYMIZATION_REQUESTED] = Set(),
            [AuditEventType.USER_ANONYMIZED] = Set("request_found", "previously_deleted"),
            [AuditEventType.DATA_EXPORTED] = Set("requested_by"),
            [AuditEventType.MEMBER_SESSIONS_REVOKED] = Set(),
        };

    /// <summary>Chaves permitidas dos 16 tipos anteriores à gestão de usuários (só as que o código grava hoje).</summary>
    public static IReadOnlyDictionary<AuditEventType, IReadOnlySet<string>> LegacyAllowedKeysByType { get; } =
        new Dictionary<AuditEventType, IReadOnlySet<string>>
        {
            [AuditEventType.CONTEXT_SWITCHED] = Set("view_mode", "active_scope"),
            [AuditEventType.TENANT_CREATED] = Set("entity"),
            [AuditEventType.TENANT_STATUS_CHANGED] = Set("status", "reason"),
            [AuditEventType.USER_STATUS_CHANGED] = Set("status", "reason", "scope"),
            [AuditEventType.SERVICE_TOKEN_ISSUED] = Set("client_id"),
            [AuditEventType.USER_CREATED] = Set("platform_role", "origin"),
            [AuditEventType.PASSWORD_CHANGED] = Set("origin"),
            [AuditEventType.LOGIN_FAILED] = Set("origin"),
        };

    /// <summary>
    /// Leitura da auditoria (EP-39, C10): devolve só as chaves permitidas do tipo, no primeiro nível do <c>metadata</c>;
    /// o resto é omitido. Tipo sem lista, JSON inválido ou que não é objeto → <c>{}</c>.
    /// </summary>
    public static IReadOnlyDictionary<string, System.Text.Json.JsonElement> FilterForRead(AuditEventType type, string? metadataJson)
    {
        var result = new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(metadataJson))
            return result;
        if (!AllowedKeysByType.TryGetValue(type, out var keys) && !LegacyAllowedKeysByType.TryGetValue(type, out keys))
            return result;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(metadataJson);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
                return result;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (keys.Contains(prop.Name))
                    result[prop.Name] = prop.Value.Clone();
            }
        }
        catch (System.Text.Json.JsonException)
        {
        }
        return result;
    }

    /// <summary>Verdadeiro se a chave é pessoal (sai na anonimização).</summary>
    public static bool IsPersonal(string key) => PersonalKeys.Contains(key);

    /// <summary>Verdadeiro se o tipo pode gravar (e a leitura pode mostrar) a chave.</summary>
    public static bool IsAllowed(AuditEventType type, string key) =>
        AllowedKeysByType.TryGetValue(type, out var keys) && keys.Contains(key);

    private static HashSet<string> Set(params string[] keys) => new(keys, StringComparer.Ordinal);
}
