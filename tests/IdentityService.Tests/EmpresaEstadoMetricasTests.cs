using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Confluent.Kafka;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Telemetry;
using IdentityService.Modules.M04Tenants;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Modules.M13Isolamento;
using IdentityService.Modules.M14Eventos;
using IdentityService.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace IdentityService.Tests;

/// <summary>
/// NEW-12 (T-009, ADR-17 §2, "Métricas e log"): o EV-06 é contado pelas métricas da outbox que já existem
/// (<c>identity.outbox.published</c> e <c>identity.outbox.failures</c>), pela etiqueta <c>topic</c>. Nenhum instrumento
/// novo e nenhuma etiqueta com tenant, CNPJ ou razão social. Produtor de teste (sem Kafka real).
/// </summary>
[Trait("Fase", "NEW12")]
[Collection("SharedContainers")]
public class EmpresaEstadoMetricasTests : IAsyncLifetime
{
    private const string Topic = "empresa_atualizada";
    private const string Published = "identity.outbox.published";
    private const string Failures = "identity.outbox.failures";

    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");

    public EmpresaEstadoMetricasTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    public Task InitializeAsync() => Task.CompletedTask;

    // Banco compartilhado: nenhum EV-06 pode sobrar para os outros testes.
    public Task DisposeAsync() => _fixture.CleanDatabaseAsync();

    // Ouve o medidor do serviço. As asserções são sempre sobre o que aconteceu DEPOIS de criado (deltas).
    private sealed class MetricRecorder : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly ConcurrentQueue<(string Name, KeyValuePair<string, object?>[] Tags)> _measurements = new();
        private readonly ConcurrentBag<string> _instruments = new();

        public MetricRecorder()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == IdentityTelemetry.MeterName)
                {
                    _instruments.Add(instrument.Name);
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
                _measurements.Enqueue((instrument.Name, tags.ToArray())));
            _listener.Start();
        }

        public IReadOnlyCollection<string> InstrumentNames => _instruments.Distinct().ToArray();

        public List<KeyValuePair<string, object?>[]> Of(string name) =>
            _measurements.Where(m => m.Name == name).Select(m => m.Tags).ToList();

        public void Dispose() => _listener.Dispose();
    }

    // Produtor de teste: confirma a entrega (como o broker) ou falha ao enviar.
    private sealed class StubProducer(bool fail) : IProducer<string, string>
    {
        public Handle Handle => throw new NotImplementedException();
        public string Name => "StubProducer";

        public Task<DeliveryResult<string, string>> ProduceAsync(string topic, Message<string, string> message, CancellationToken cancellationToken = default)
        {
            if (fail)
            {
                throw new KafkaException(new Error(ErrorCode.BrokerNotAvailable, "Broker indisponível (teste)"));
            }

            return Task.FromResult(new DeliveryResult<string, string> { Topic = topic, Message = message, Status = PersistenceStatus.Persisted });
        }

        public Task<DeliveryResult<string, string>> ProduceAsync(TopicPartition topicPartition, Message<string, string> message, CancellationToken cancellationToken = default) =>
            ProduceAsync(topicPartition.Topic, message, cancellationToken);

        public void Produce(string topic, Message<string, string> message, Action<DeliveryReport<string, string>>? deliveryHandler = null) => throw new NotImplementedException();
        public void Produce(TopicPartition topicPartition, Message<string, string> message, Action<DeliveryReport<string, string>>? deliveryHandler = null) => throw new NotImplementedException();
        public int Poll(TimeSpan timeout) => 0;
        public int Flush(TimeSpan timeout) => 0;
        public void Flush(CancellationToken cancellationToken = default) { }
        public void InitTransactions(TimeSpan timeout) { }
        public void BeginTransaction() { }
        public void CommitTransaction(TimeSpan timeout) { }
        public void CommitTransaction() { }
        public void AbortTransaction(TimeSpan timeout) { }
        public void AbortTransaction() { }
        public void SendOffsetsToTransaction(IEnumerable<TopicPartitionOffset> offsets, IConsumerGroupMetadata groupMetadata, TimeSpan timeout) { }
        public void SetSaslCredentials(string username, string password) { }
        public int AddBrokers(string brokers) => 0;
        public void Dispose() { }
    }

    private OutboxPublisherWorker CreateWorker(IProducer<string, string> producer)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => _fixture.CreateDbContext(new AuthContext { BypassTenantFilter = true }));
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        return new OutboxPublisherWorker(scopeFactory, producer, TimeProvider.System, new LoggerFactory().CreateLogger<OutboxPublisherWorker>());
    }

    private sealed record Seeded(Guid TenantId, string Cnpj, string LegalName);

    // Um tenant e o EV-06 dele na outbox, gravados pelo caminho real (leitor do banco + EnqueueTenantState).
    private async Task<Seeded> SeedEv06Async()
    {
        await _fixture.CleanDatabaseAsync();
        var groupId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var cnpj = Random.Shared.NextInt64(10_000_000_000_000, 99_999_999_999_999).ToString();
        var legalName = $"Razão Social Métricas {Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;

        await using (var db = _fixture.CreateDbContext(new AuthContext { BypassTenantFilter = true }))
        {
            db.EconomicGroups.Add(new EconomicGroup { Id = groupId, Name = $"Grupo {groupId:N}", Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
            db.Tenants.Add(new Tenant
            {
                Id = tenantId, GroupId = groupId, Cnpj = cnpj, LegalName = legalName, BranchType = BranchType.HQ, GeoLat = -15.79m, GeoLng = -47.88m,
                Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now
            });
            db.TenantScopes.Add(new TenantScope { Id = Guid.CreateVersion7(), TenantId = tenantId, Scope = OperationalScope.BUYER, IsActive = true, CreatedAt = now });
            await db.SaveChangesAsync();
        }

        var auth = new AuthContext { BypassTenantFilter = true, UserId = Guid.NewGuid(), ActiveScope = OperationalScope.TENANT_ADMIN, AllowedTenants = [tenantId] };
        await using var write = _fixture.CreateDbContext(auth);
        var state = await new TenantStateReader(write, new TenantIsolation()).GetTenantStateAsync(tenantId);
        new EventOutbox(write, auth, _signingKey, TimeProvider.System).EnqueueTenantState(state!);
        await write.SaveChangesAsync();
        return new Seeded(tenantId, cnpj, legalName);
    }

    private static void AssertTagsAreOnlyTopic(KeyValuePair<string, object?>[] tags, Seeded seed, params string[] allowedKeys)
    {
        Assert.All(tags, t => Assert.Contains(t.Key, allowedKeys));
        var text = string.Join('|', tags.Select(t => $"{t.Key}={t.Value}"));
        Assert.DoesNotContain(seed.TenantId.ToString("D"), text);
        Assert.DoesNotContain(seed.Cnpj, text);
        Assert.DoesNotContain(seed.LegalName, text);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_007_1_Ev06Confirmado_ContaPublicadoComTopicoEmpresaAtualizada()
    {
        var seed = await SeedEv06Async();
        using var recorder = new MetricRecorder();

        var processed = await CreateWorker(new StubProducer(fail: false)).ProcessBatchAsync();
        Assert.Equal(1, processed);

        // Confirmado pelo broker: published conta 1, com topic = empresa_atualizada, e nenhuma falha.
        var published = recorder.Of(Published);
        var tags = Assert.Single(published);
        Assert.Equal(Topic, tags.Single(t => t.Key == "topic").Value);
        AssertTagsAreOnlyTopic(tags, seed, "topic");
        Assert.Empty(recorder.Of(Failures));

        // Nenhum instrumento novo para o EV-06: os mesmos instrumentos da outbox servem a todos os tópicos.
        Assert.DoesNotContain(recorder.InstrumentNames, n => n.Contains("empresa", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(Published, recorder.InstrumentNames);
        Assert.Contains(Failures, recorder.InstrumentNames);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_007_2_Ev06Falha_ContaFalhaComTopicoEmpresaAtualizada()
    {
        var seed = await SeedEv06Async();
        using var recorder = new MetricRecorder();

        var processed = await CreateWorker(new StubProducer(fail: true)).ProcessBatchAsync();
        Assert.Equal(0, processed);

        // Falha de publicação: failures conta 1 com topic = empresa_atualizada (ainda não final: é a 1ª tentativa).
        var failures = recorder.Of(Failures);
        var tags = Assert.Single(failures);
        Assert.Equal(Topic, tags.Single(t => t.Key == "topic").Value);
        Assert.Equal(false, tags.Single(t => t.Key == "final").Value);
        AssertTagsAreOnlyTopic(tags, seed, "topic", "final");
        Assert.Empty(recorder.Of(Published));

        // A mensagem segue PENDING para nova tentativa (RN-169), e nenhum instrumento novo foi criado.
        await using var db = _fixture.CreateDbContext(new AuthContext { BypassTenantFilter = true });
        var message = await db.OutboxMessages.AsNoTracking().SingleAsync(m => m.Topic == Topic);
        Assert.Equal(OutboxStatus.PENDING, message.Status);
        Assert.Equal(1, message.RetryCount);
        Assert.DoesNotContain(recorder.InstrumentNames, n => n.Contains("empresa", StringComparison.OrdinalIgnoreCase));
    }
}
