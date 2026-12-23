namespace IdentityService.Modules.M11Esquema.Persistence.Enums;

public enum AuditEventType
{
    LOGIN_SUCCESS,
    LOGIN_FAILED,
    USER_LOCKED,
    TOKEN_REFRESHED,
    TOKEN_REUSE_DETECTED,
    LOGOUT,
    USER_STATUS_CHANGED,
    USER_CREATED,
    PASSWORD_CHANGED,
    TEMP_PASSWORD_REISSUED,

    // Gestão de usuários (feature 006, Pedido 1).
    USER_DELETED,
    USER_RESTORED,
    USER_UPDATED,
    EMAIL_CHANGE_REQUESTED,
    USER_UNLOCKED,
    SESSION_REVOKED,
    SESSIONS_LISTED,
    INVITE_SENT,
    INVITE_ACCEPTED,
    ANONYMIZATION_REQUESTED,
    USER_ANONYMIZED,
    DATA_EXPORTED,

    // Projetos (feature 007, EP-52).
    PROJECT_CREATED,
    PROJECT_UPDATED,
    PROJECT_STATUS_CHANGED,

    // Acessos (feature 007, EP-53).
    PROJECT_ACCESS_GRANTED,
    PROJECT_ACCESS_ROLE_CHANGED,
    PROJECT_ACCESS_REMOVED,

    // Segundo fator (feature 007, EP-55 a EP-58).
    MFA_ENABLED,
    MFA_DEVICE_CHANGED,
    MFA_DISABLED,
    MFA_RECOVERY_CODES_GENERATED,

    // Senha certa no login que responde pedindo o código ou o cadastro do segundo fator (feature 007, T-014d).
    LOGIN_MFA_REQUIRED
}
