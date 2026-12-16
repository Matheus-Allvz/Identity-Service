using IdentityService.Modules.M01Login.PasswordReset.Mail;

namespace IdentityService.Modules.M01Login.PasswordReset;

/// <summary>
/// T-026 (C6, TDD §4.6.6): tipo de mensagem da fila de e-mail. Cada um tem o seu modelo. Na especificação:
/// <c>RESET_CODE</c>, <c>INVITE_CODE</c>, <c>EMAIL_CHANGE_CODE</c> e <c>EMAIL_CHANGED_NOTICE</c>.
/// </summary>
public enum MailMessageKind
{
    ResetCode,
    InviteCode,
    EmailChangeCode,
    EmailChangedNotice
}

/// <summary>Resultado do pedido (EP-24) na métrica <c>identity.password_reset.requests{result}</c> (ADR-18 §2.11).</summary>
public enum PasswordResetRequestResult
{
    Enviado,
    Inelegivel,
    Limitado,
    Desligado
}

/// <summary>Tipo do e-mail na métrica <c>identity.password_reset.emails{kind}</c>.</summary>
public enum PasswordResetEmailKind
{
    Code,
    Changed,
    InviteCode,
    EmailChangeCode,
    EmailChangedNotice
}

/// <summary>Resultado do envio na métrica <c>identity.password_reset.emails{result}</c>.</summary>
public enum PasswordResetEmailResult
{
    Ok,
    Falha
}

/// <summary>Resultado da redefinição (EP-25) na métrica <c>identity.password_reset.confirms{result}</c>.</summary>
public enum PasswordResetConfirmResult
{
    Sucesso,
    Invalido
}

/// <summary>
/// Contrato entre as trilhas (T-002): envio dos e-mails pelo Resend. A trilha A chama; a trilha B implementa. O padrão
/// registrado é um dublê que não envia nada. Nunca recebe nem registra a chave; o código em claro só passa por aqui.
/// </summary>
public interface IPasswordResetMailer
{
    /// <summary>E-mail com o código (<c>XXXX-XXXX</c>). Devolve <c>true</c> se o provedor aceitou.</summary>
    Task<bool> SendCodeAsync(string email, string code, CancellationToken cancellationToken = default);

    /// <summary>E-mail de aviso "sua senha foi alterada" (Q-2). Devolve <c>true</c> se o provedor aceitou.</summary>
    Task<bool> SendPasswordChangedAsync(string email, DateTimeOffset changedAt, CancellationToken cancellationToken = default);

    /// <summary>
    /// T-026 (C6): e-mail já montado pelo modelo do tipo (convite, código de troca de e-mail, aviso de e-mail trocado).
    /// Devolve <c>true</c> se o provedor aceitou. O padrão não envia nada.
    /// </summary>
    Task<bool> SendMessageAsync(
        MailMessageKind kind, string email, PasswordResetEmailContent content, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);
}

/// <summary>
/// Contrato entre as trilhas (T-002): aviso de senha alterada, chamado pelo EP-25 DEPOIS do commit. Não espera o envio
/// e nunca afeta o <c>204</c>. O padrão não faz nada.
/// </summary>
public interface IPasswordChangedNotifier
{
    void NotifyPasswordChanged(string email, DateTimeOffset changedAt);
}

/// <summary>Contrato entre as trilhas (T-002): contadores da feature, com etiquetas fixas. O padrão não faz nada.</summary>
public interface IPasswordResetMetrics
{
    void Request(PasswordResetRequestResult result);
    void Email(PasswordResetEmailKind kind, PasswordResetEmailResult result);
    void Confirm(PasswordResetConfirmResult result);
}

/// <summary>Padrão inerte: não envia nada e responde como se o provedor tivesse recusado.</summary>
public sealed class NoopPasswordResetMailer : IPasswordResetMailer
{
    public Task<bool> SendCodeAsync(string email, string code, CancellationToken cancellationToken = default) => Task.FromResult(false);

    public Task<bool> SendPasswordChangedAsync(string email, DateTimeOffset changedAt, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);
}

/// <summary>Padrão inerte: não avisa.</summary>
public sealed class NoopPasswordChangedNotifier : IPasswordChangedNotifier
{
    public void NotifyPasswordChanged(string email, DateTimeOffset changedAt)
    {
    }
}

/// <summary>Padrão inerte: não conta.</summary>
public sealed class NoopPasswordResetMetrics : IPasswordResetMetrics
{
    public void Request(PasswordResetRequestResult result)
    {
    }

    public void Email(PasswordResetEmailKind kind, PasswordResetEmailResult result)
    {
    }

    public void Confirm(PasswordResetConfirmResult result)
    {
    }
}
