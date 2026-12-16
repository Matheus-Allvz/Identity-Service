using IdentityService.Modules.M00Transversal.Telemetry;

namespace IdentityService.Modules.M01Login.PasswordReset;

/// <summary>
/// NEW-13 (T-011, ADR-18 §2.11): contadores reais da recuperação de senha, no padrão do <see cref="IdentityTelemetry"/>.
/// Só etiquetas de valor fixo (os enums viram texto fixo): nunca e-mail, <c>user_id</c>, IP, código nem senha. Inerte sem
/// exportador (a API nativa só conta), então fica registrado também com a funcionalidade desligada, para o resultado
/// <c>desligado</c> aparecer.
/// </summary>
public sealed class TelemetryPasswordResetMetrics : IPasswordResetMetrics
{
    public void Request(PasswordResetRequestResult result) => IdentityTelemetry.PasswordResetRequest(result switch
    {
        PasswordResetRequestResult.Enviado => "enviado",
        PasswordResetRequestResult.Inelegivel => "inelegivel",
        PasswordResetRequestResult.Limitado => "limitado",
        _ => "desligado"
    });

    public void Email(PasswordResetEmailKind kind, PasswordResetEmailResult result) => IdentityTelemetry.PasswordResetEmail(
        kind switch
        {
            PasswordResetEmailKind.Code => "code",
            PasswordResetEmailKind.Changed => "changed",
            PasswordResetEmailKind.InviteCode => "invite_code",
            PasswordResetEmailKind.EmailChangeCode => "email_change_code",
            _ => "email_changed_notice"
        },
        result == PasswordResetEmailResult.Ok ? "ok" : "falha");

    public void Confirm(PasswordResetConfirmResult result) => IdentityTelemetry.PasswordResetConfirm(
        result == PasswordResetConfirmResult.Sucesso ? "sucesso" : "invalido");
}
