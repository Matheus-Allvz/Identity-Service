using System.Diagnostics.Metrics;
using System.Reflection;
using Npgsql;
using OpenTelemetry.Extensions.AWS.Trace;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace IdentityService.Modules.M00Transversal.Telemetry;

// NEW-07: ponto único de instrumentação. As métricas usam a API nativa System.Diagnostics.Metrics,
// por isso contar é sempre barato e inerte; só há exportação quando OTEL_EXPORTER_OTLP_ENDPOINT existe.
// RN-NEW07.2: nenhuma etiqueta leva identificadores de utilizador, tenant, token ou jti.
public static class IdentityTelemetry
{
    public const string MeterName = "IdentityService";

    private static readonly Meter Meter = new(MeterName);

    private static readonly Counter<long> TokensIssuedCounter =
        Meter.CreateCounter<long>("identity.tokens.issued", description: "Access tokens emitidos");

    private static readonly Counter<long> ProblemsCounter =
        Meter.CreateCounter<long>("identity.problems", description: "Respostas de erro RFC 9457 por código");

    private static readonly Counter<long> DenylistHitsCounter =
        Meter.CreateCounter<long>("identity.denylist.hits", description: "Pedidos recusados pela denylist");

    private static readonly Counter<long> JwksRequestsCounter =
        Meter.CreateCounter<long>("identity.jwks.requests", description: "Pedidos ao JWKS");

    private static readonly Counter<long> OutboxPublishedCounter =
        Meter.CreateCounter<long>("identity.outbox.published", description: "Eventos confirmados pelo broker");

    private static readonly Counter<long> OutboxFailuresCounter =
        Meter.CreateCounter<long>("identity.outbox.failures", description: "Falhas de publicação de eventos");

    // NEW-13 (ADR-18 §2.11): recuperação de senha. Etiquetas de valor fixo; nunca e-mail, user_id, IP nem código.
    private static readonly Counter<long> PasswordResetRequestsCounter =
        Meter.CreateCounter<long>("identity.password_reset.requests", description: "Pedidos de recuperação de senha por resultado");

    private static readonly Counter<long> PasswordResetEmailsCounter =
        Meter.CreateCounter<long>("identity.password_reset.emails", description: "E-mails da recuperação de senha por tipo e resultado");

    private static readonly Counter<long> PasswordResetConfirmsCounter =
        Meter.CreateCounter<long>("identity.password_reset.confirms", description: "Redefinições de senha por resultado");

    // Feature 006 (T-049): gestão de usuários. Etiquetas de valor fixo; nunca e-mail, nome, user_id, tenant_id nem IP.
    private static readonly Counter<long> MemberChangeCounter =
        Meter.CreateCounter<long>("identity.member_change", description: "Mutações de vínculo de membro por operação");

    private static readonly Counter<long> SessionsRevokedCounter =
        Meter.CreateCounter<long>("identity.sessions_revoked", description: "Sessões (famílias de refresh) revogadas por motivo");

    private static readonly Counter<long> UserLifecycleCounter =
        Meter.CreateCounter<long>("identity.user_lifecycle", description: "Operações do ciclo de vida da conta por operação");

    private static readonly Counter<long> MailEnqueuedCounter =
        Meter.CreateCounter<long>("identity.mail_enqueued", description: "E-mails enfileirados por tipo");

    private static readonly Counter<long> MailQueueFullCounter =
        Meter.CreateCounter<long>("identity.mail_queue_full", description: "E-mails recusados por fila cheia, por tipo");

    private static readonly Counter<long> ProtectionRefusedCounter =
        Meter.CreateCounter<long>("identity.protection_refused", description: "Operações recusadas por regra de proteção (ERR-CTX-009), por regra");

    // op: add | roles | update | status | remove
    public static void MemberChange(string op) =>
        MemberChangeCounter.Add(1, new KeyValuePair<string, object?>("op", op));

    // reason: operação de revogação (user_everywhere, user_in_tenants, own_family, family_by_admin); só conta se revogou algo
    public static void SessionsRevoked(string reason, int families)
    {
        if (families > 0)
        {
            SessionsRevokedCounter.Add(families, new KeyValuePair<string, object?>("reason", reason));
        }
    }

    // op: delete | restore | anonymize | anonymization_request | unlock | create | invite_accept
    public static void UserLifecycle(string op) =>
        UserLifecycleCounter.Add(1, new KeyValuePair<string, object?>("op", op));

    // kind: invite_code | email_change_code | email_changed_notice
    public static void MailEnqueued(string kind) =>
        MailEnqueuedCounter.Add(1, new KeyValuePair<string, object?>("kind", kind));

    public static void MailQueueFull(string kind) =>
        MailQueueFullCounter.Add(1, new KeyValuePair<string, object?>("kind", kind));

    // rule: last_tenant_admin | last_tenant_owner | last_platform_admin | self_target | anonymized_account
    public static void ProtectionRefused(string rule) =>
        ProtectionRefusedCounter.Add(1, new KeyValuePair<string, object?>("rule", rule));

    // kind: user | impersonation | service
    public static void TokenIssued(string kind, string viewMode) =>
        TokensIssuedCounter.Add(1, new KeyValuePair<string, object?>("kind", kind), new KeyValuePair<string, object?>("view_mode", viewMode));

    public static void Problem(string code, int status) =>
        ProblemsCounter.Add(1, new KeyValuePair<string, object?>("code", code), new KeyValuePair<string, object?>("status", status));

    // kind: jti | user | tenant
    public static void DenylistHit(string kind) =>
        DenylistHitsCounter.Add(1, new KeyValuePair<string, object?>("kind", kind));

    public static void JwksRequested() => JwksRequestsCounter.Add(1);

    public static void OutboxPublished(string topic) =>
        OutboxPublishedCounter.Add(1, new KeyValuePair<string, object?>("topic", topic));

    // final = true quando a mensagem esgotou as tentativas e ficou FAILED
    public static void OutboxFailed(string topic, bool final) =>
        OutboxFailuresCounter.Add(1, new KeyValuePair<string, object?>("topic", topic), new KeyValuePair<string, object?>("final", final));

    // result: enviado | inelegivel | limitado | desligado
    public static void PasswordResetRequest(string result) =>
        PasswordResetRequestsCounter.Add(1, new KeyValuePair<string, object?>("result", result));

    // kind: code | changed; result: ok | falha
    public static void PasswordResetEmail(string kind, string result) =>
        PasswordResetEmailsCounter.Add(1, new KeyValuePair<string, object?>("kind", kind), new KeyValuePair<string, object?>("result", result));

    // result: sucesso | invalido
    public static void PasswordResetConfirm(string result) =>
        PasswordResetConfirmsCounter.Add(1, new KeyValuePair<string, object?>("result", result));

    public static IServiceCollection AddIdentityTelemetry(this IServiceCollection services, IConfiguration configuration)
    {
        var otlpActive = !string.IsNullOrWhiteSpace(configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);
        services.AddSingleton(new TelemetryState(otlpActive));

        // RN-NEW07.3: sem endpoint OTLP não há SDK, exportador nem threads de exportação.
        if (!otlpActive)
        {
            return services;
        }

        var version = typeof(IdentityTelemetry).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

        // Endpoint, protocolo e amostragem seguem as variáveis OTEL_* padrão, lidas pelo próprio SDK
        // (OTEL_TRACES_SAMPLER, OTEL_TRACES_SAMPLER_ARG...). O nome do serviço é OTEL_SERVICE_NAME
        // quando definido; o padrão continua identity-service.
        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(ObservabilitySettings.OtelServiceName(configuration), serviceVersion: version))
            .WithMetrics(metrics => metrics
                .AddMeter(MeterName)
                .AddAspNetCoreInstrumentation()
                .AddRuntimeInstrumentation()
                .AddOtlpExporter())
            .WithTracing(tracing => tracing
                // NEW-09: IDs de trace no formato do X-Ray (carimbo de tempo nos 8 primeiros hex). Sem o
                // propagador X-Ray até a Q-181 ser respondida (ADR-14).
                .AddXRayTraceId()
                .AddAspNetCoreInstrumentation(options =>
                    options.Filter = context => !context.Request.Path.StartsWithSegments("/health"))
                .AddNpgsql()
                .AddOtlpExporter());

        return services;
    }
}
