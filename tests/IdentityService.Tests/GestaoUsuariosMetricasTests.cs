using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using IdentityService.Modules.M00Transversal.Audit;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M00Transversal.Telemetry;
using IdentityService.Modules.M01Login.PasswordReset;
using IdentityService.Modules.M01Login.PasswordReset.Mail;
using IdentityService.Modules.M05Membros;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IdentityService.Tests;

/// <summary>T-049 (feature 006): as 6 métricas da gestão de usuários sobem e o log de mutação não leva dado pessoal.</summary>
[Trait("Fase", "G006")]
[Collection("SharedContainers")]
public class GestaoUsuariosMetricasTests
{
    private readonly TestcontainersFixture _fixture;

    public GestaoUsuariosMetricasTests(TestcontainersFixture fixture) => _fixture = fixture;

    private sealed class Recorder : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly ConcurrentQueue<(string Name, long Value, Dictionary<string, string> Tags)> _items = new();

        public Recorder()
        {
            _listener.InstrumentPublished = (i, l) =>
            {
                if (i.Meter.Name == IdentityTelemetry.MeterName) l.EnableMeasurementEvents(i);
            };
            _listener.SetMeasurementEventCallback<long>((i, v, tags, _) =>
                _items.Enqueue((i.Name, v, tags.ToArray().ToDictionary(t => t.Key, t => Convert.ToString(t.Value) ?? ""))));
            _listener.Start();
        }

        public long Sum(string name, string tag, string value) =>
            _items.Where(m => m.Name == name && m.Tags.GetValueOrDefault(tag) == value).Sum(m => m.Value);

        public void Dispose() => _listener.Dispose();
    }

    private sealed class CaptureLogger : ILogger<AuditLog>
    {
        public ConcurrentQueue<string> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue(formatter(state, exception));
    }

    private sealed class NoMetrics : IPasswordResetMetrics
    {
        public void Request(PasswordResetRequestResult result) { }
        public void Email(PasswordResetEmailKind kind, PasswordResetEmailResult result) { }
        public void Confirm(PasswordResetConfirmResult result) { }
    }

    [Fact(Timeout = 60000)]
    public async Task Contadores_sobem_e_o_log_de_mutacao_nao_leva_email_nem_nome()
    {
        await _fixture.CleanDatabaseAsync();
        using var rec = new Recorder();
        var ctx = new AuthContext { IpAddress = "198.51.100.7", CorrelationId = Guid.CreateVersion7() };
        await using var db = _fixture.CreateDbContext(ctx);
        var log = new CaptureLogger();
        var audit = new AuditLog(db, ctx, TimeProvider.System, log);
        var actor = Guid.NewGuid();
        var target = Guid.NewGuid();

        // Auditoria: a metadata traz dado pessoal de propósito; o log não pode repeti-lo.
        var pessoal = new { email = "fulano.secreto@exemplo.com", name = "Fulano Secreto" };
        audit.Append(AuditEventType.MEMBER_ROLES_CHANGED, target, actor, Guid.NewGuid(), null, null, pessoal);
        audit.Append(AuditEventType.MEMBER_REMOVED, target, actor, Guid.NewGuid(), null, null, pessoal);
        audit.Append(AuditEventType.USER_DELETED, target, actor, null, null, null, pessoal);
        audit.Append(AuditEventType.USER_RESTORED, target, actor, null, null, null, pessoal);
        audit.Append(AuditEventType.LOGIN_SUCCESS, target, null, null, null, null, pessoal);

        Assert.Equal(1, rec.Sum("identity.member_change", "op", "roles"));
        Assert.Equal(1, rec.Sum("identity.member_change", "op", "remove"));
        Assert.Equal(1, rec.Sum("identity.user_lifecycle", "op", "delete"));
        Assert.Equal(1, rec.Sum("identity.user_lifecycle", "op", "restore"));
        Assert.Equal(4, log.Lines.Count); // login não é mutação
        Assert.All(log.Lines, l =>
        {
            Assert.Contains(ctx.CorrelationId.ToString(), l);
            Assert.Contains(actor.ToString(), l);
            Assert.Contains(target.ToString(), l);
            Assert.DoesNotContain("fulano.secreto", l);
            Assert.DoesNotContain("Fulano", l);
        });

        // Sessões revogadas e recusa de proteção.
        IdentityTelemetry.SessionsRevoked("user_in_tenants", 3);
        IdentityTelemetry.SessionsRevoked("user_in_tenants", 0);
        Assert.Equal(3, rec.Sum("identity.sessions_revoked", "reason", "user_in_tenants"));

        var ex = MemberProtection.Refuse("last_tenant_admin");
        Assert.Equal("ERR-CTX-009", ex.Code);
        Assert.Equal(1, rec.Sum("identity.protection_refused", "rule", "last_tenant_admin"));

        // E-mail: enfileirado e fila cheia.
        var settings = PasswordResetSettings.Resolve(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [PasswordResetSettings.EnabledVariable] = "true",
            [PasswordResetSettings.ApiKeyVariable] = "chave-de-teste",
            [PasswordResetSettings.EmailFromVariable] = "Portal <nao-responda@exemplo.com>"
        }).Build());
        var mail = new TransactionalMail(new PasswordResetQueue(), settings, new NoMetrics(), ctx, NullLogger<TransactionalMail>.Instance);
        Assert.True(mail.SendingEnabled);
        for (var i = 0; i < PasswordResetQueue.Capacity; i++)
            mail.EnqueueCodeOrFail(MailMessageKind.InviteCode, $"a{i}@exemplo.com", "ABCD-EFGH", TimeSpan.FromHours(1));
        Assert.Equal(PasswordResetQueue.Capacity, rec.Sum("identity.mail_enqueued", "kind", "invite_code"));
        Assert.Throws<ApiErrorException>(() =>
            mail.EnqueueCodeOrFail(MailMessageKind.EmailChangeCode, "b@exemplo.com", "ABCD-EFGH", TimeSpan.FromHours(1)));
        Assert.Equal(1, rec.Sum("identity.mail_queue_full", "kind", "email_change_code"));
    }
}
