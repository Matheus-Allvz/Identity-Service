using System.Diagnostics;
using System.Text;
using Confluent.Kafka;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Modules.M14Eventos;
using IdentityService.Tests.Fixtures;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace IdentityService.Tests;

/// <summary>
/// A-01 (QA E2E): com o Kafka fora, o status da outbox tem de refletir a confirmação real do broker: cada evento chega
/// uma única vez ao tópico e nenhum vira FAILED enquanto o producer ainda pode entregá-lo.
/// </summary>
[Trait("Fase", "QA")]
[Collection("SharedContainers")]
public class QaOutboxTests
{
    private readonly TestcontainersFixture _fixture;

    public QaOutboxTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    // Producer montado pelo mesmo registro de produção, com a configuração dada.
    private IProducer<string, string> ProductionProducer(params (string Key, string Value)[] extra)
    {
        var values = new Dictionary<string, string?> { ["KAFKA_BOOTSTRAP_SERVERS"] = _fixture.GetKafkaBootstrapServers() };
        foreach (var (key, value) in extra)
        {
            values[key] = value;
        }

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        services.AddLogging();
        services.AddM14Eventos(null);
        return services.BuildServiceProvider().GetRequiredService<IProducer<string, string>>();
    }

    private OutboxPublisherWorker CreateWorker(IProducer<string, string> producer)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => _fixture.CreateDbContext(new AuthContext { BypassTenantFilter = true }));
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        return new OutboxPublisherWorker(scopeFactory, producer, TimeProvider.System, new LoggerFactory().CreateLogger<OutboxPublisherWorker>());
    }

    private async Task<List<Guid>> SeedAsync(int count)
    {
        await _fixture.CleanDatabaseAsync();
        var ids = new List<Guid>();
        var now = DateTimeOffset.UtcNow;
        await using var db = _fixture.CreateDbContext(new AuthContext { BypassTenantFilter = true });
        for (var i = 0; i < count; i++)
        {
            var id = Guid.CreateVersion7(now.AddMilliseconds(i));
            ids.Add(id);
            db.OutboxMessages.Add(new OutboxMessage
            {
                Id = id,
                Topic = "usuario_bloqueado",
                PartitionKey = id.ToString("D"),
                Headers = "{\"event_id\":\"" + id.ToString("D") + "\"}",
                Payload = "{\"qa\":\"a01\"}",
                Status = OutboxStatus.PENDING,
                RetryCount = 0,
                CreatedAt = now.AddMilliseconds(i)
            });
        }

        await db.SaveChangesAsync();
        return ids;
    }

    private async Task DockerAsync(string verb)
    {
        var psi = new ProcessStartInfo("docker", $"{verb} {_fixture.Kafka.Id}") { CreateNoWindow = true, UseShellExecute = false };
        using var process = Process.Start(psi)!;
        await process.WaitForExitAsync();
    }

    private async Task<Dictionary<Guid, int>> CountDeliveriesAsync(IReadOnlyCollection<Guid> expected, TimeSpan wait)
    {
        var config = new ConsumerConfig
        {
            BootstrapServers = _fixture.GetKafkaBootstrapServers(),
            GroupId = $"qa-a01-{Guid.NewGuid():N}",
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = false
        };
        using var consumer = new ConsumerBuilder<string, string>(config).Build();
        consumer.Subscribe("usuario_bloqueado");

        var counts = expected.ToDictionary(id => id, _ => 0);
        var deadline = DateTime.UtcNow + wait;
        while (DateTime.UtcNow < deadline)
        {
            ConsumeResult<string, string>? result;
            try
            {
                result = consumer.Consume(TimeSpan.FromMilliseconds(500));
            }
            catch (ConsumeException ex) when (ex.Error.Code == ErrorCode.UnknownTopicOrPart)
            {
                await Task.Delay(200);
                continue;
            }

            if (result != null && result.Message.Headers.TryGetLastBytes("event_id", out var bytes) &&
                Guid.TryParse(Encoding.UTF8.GetString(bytes), out var id) && counts.ContainsKey(id))
            {
                counts[id]++;
            }
        }

        return counts;
    }

    private async Task<List<OutboxMessage>> ReloadAsync(IEnumerable<Guid> ids)
    {
        await using var db = _fixture.CreateDbContext(new AuthContext { BypassTenantFilter = true });
        var set = ids.ToHashSet();
        return db.OutboxMessages.Where(m => set.Contains(m.Id)).OrderBy(m => m.CreatedAt).ToList();
    }

    [Fact(Timeout = 180000)]
    public async Task A01_QuedaCurtaDoBroker_NaoGastaTentativaEEntregaCadaEventoUmaVez()
    {
        var ids = await SeedAsync(3);
        using var producer = ProductionProducer(); // timeout de entrega padrão (30 s)
        var worker = CreateWorker(producer);

        await DockerAsync("pause");
        Task<int> batch;
        try
        {
            batch = worker.ProcessBatchAsync();
            await Task.Delay(6000); // broker fora por alguns segundos, bem abaixo do timeout de entrega
        }
        finally
        {
            await DockerAsync("unpause");
        }

        Assert.Equal(3, await batch); // o producer ainda entregou: nada foi considerado falha

        var stored = await ReloadAsync(ids);
        Assert.All(stored, m =>
        {
            Assert.Equal(OutboxStatus.PUBLISHED, m.Status);
            Assert.Equal(0, m.RetryCount);
        });

        var counts = await CountDeliveriesAsync(ids, TimeSpan.FromSeconds(10));
        Assert.All(counts, kv => Assert.Equal(1, kv.Value));
    }

    [Fact(Timeout = 240000)]
    public async Task A01_QuedaLonga_RetentaSemFailedPrematuroEEntregaUmaVezAoVoltar()
    {
        var ids = await SeedAsync(2);
        // Timeout de entrega curto só para forçar a desistência do producer dentro do teste.
        using var producer = ProductionProducer(("KAFKA_MESSAGE_TIMEOUT_MS", "1000"));
        var worker = CreateWorker(producer);

        await DockerAsync("pause");
        try
        {
            await worker.ProcessBatchAsync();
            await worker.ProcessBatchAsync();

            // Duas tentativas fracassadas: segue PENDING com retry_count 2 (a RF-14 só encerra na quinta).
            var duringOutage = await ReloadAsync(ids);
            Assert.All(duringOutage, m =>
            {
                Assert.Equal(OutboxStatus.PENDING, m.Status);
                Assert.Equal(2, m.RetryCount);
            });
        }
        finally
        {
            await DockerAsync("unpause");
        }

        await Task.Delay(3000); // broker volta a ficar pronto

        Assert.Equal(2, await worker.ProcessBatchAsync());
        var stored = await ReloadAsync(ids);
        Assert.All(stored, m => Assert.Equal(OutboxStatus.PUBLISHED, m.Status));

        // Nada saiu do broker enquanto ele esteve fora: cada evento chegou uma única vez.
        var counts = await CountDeliveriesAsync(ids, TimeSpan.FromSeconds(10));
        Assert.All(counts, kv => Assert.Equal(1, kv.Value));
    }

    [Fact(Timeout = 60000)]
    public async Task A01_Lote_ComBrokerFora_NaoSegura_N_VezesOTimeout()
    {
        var ids = await SeedAsync(20);
        using var producer = ProductionProducer(("KAFKA_MESSAGE_TIMEOUT_MS", "2000"));
        var worker = CreateWorker(producer);

        await DockerAsync("pause");
        var stopwatch = Stopwatch.StartNew();
        try
        {
            await worker.ProcessBatchAsync();
        }
        finally
        {
            stopwatch.Stop();
            await DockerAsync("unpause");
        }

        // Antes, 20 mensagens esperavam uma a uma (20 x timeout); agora o lote espera o timeout uma vez.
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(15), $"levou {stopwatch.Elapsed.TotalSeconds:F1} s");
        var stored = await ReloadAsync(ids);
        Assert.All(stored, m => Assert.Equal(1, m.RetryCount));
        await Task.Delay(2000);
    }

    [Theory]
    [InlineData(null, 30000)]
    [InlineData("5000", 5000)]
    public void A01_TimeoutDeEntrega_PadraoEConfiguravel(string? raw, int expected)
    {
        var values = new Dictionary<string, string?>();
        if (raw != null)
        {
            values["KAFKA_MESSAGE_TIMEOUT_MS"] = raw;
        }

        Assert.Equal(expected, ModuleRegistration.ReadMessageTimeoutMs(new ConfigurationBuilder().AddInMemoryCollection(values).Build()));
    }

    [Theory]
    [InlineData("999")]
    [InlineData("300001")]
    [InlineData("abc")]
    public void A01_TimeoutDeEntregaInvalido_ImpedeASubida(string raw)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["KAFKA_MESSAGE_TIMEOUT_MS"] = raw }).Build();
        Assert.Throws<InvalidOperationException>(() => ModuleRegistration.ReadMessageTimeoutMs(config));
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddM14Eventos(config));
    }
}
