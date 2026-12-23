using System.Security.Cryptography;
using System.Text;
using IdentityService.Tests.Fixtures;
using StackExchange.Redis;
using Xunit;

namespace AuthGateway.Tests;

[Collection("SharedContainers")]
public class GatewaySessionsTests(TestcontainersFixture fixture) : IAsyncLifetime
{
    private readonly TestTimeProvider _relogio = new();
    private ConnectionMultiplexer _redis = null!;
    private GatewaySessions _sessoes = null!;

    public async Task InitializeAsync()
    {
        _redis = await ConnectionMultiplexer.ConnectAsync(fixture.GetRedisConnectionString() + ",allowAdmin=true");
        await _redis.GetServers()[0].FlushDatabaseAsync();
        _sessoes = new GatewaySessions(_redis, _relogio);
    }

    public async Task DisposeAsync() => await _redis.DisposeAsync();

    private GatewaySession Nova() => new(Guid.NewGuid(), "pessoa@example.test", "Pessoa", false, "acesso", _relogio.GetUtcNow().AddMinutes(15), "renovacao",
        [new ProjectView("planner", "Planner", new Uri("https://planner.exemplo.test/a?b=1"), "P", "USER")], _relogio.GetUtcNow(), _relogio.GetUtcNow());

    private static string Chave(string cookie) => "gw:sess:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(cookie)));

    private async Task<TimeSpan> PrazoAsync(string cookie) => (await _redis.GetDatabase().KeyTimeToLiveAsync(Chave(cookie)))!.Value;

    [Fact]
    public async Task Sessao_volta_como_foi_guardada()
    {
        var nova = Nova();
        var cookie = await _sessoes.CreateAsync(nova, default);
        var lida = await _sessoes.GetAsync(cookie, default);

        Assert.Equal(43, cookie.Length); // 256 bits em base64url
        Assert.Equal(nova.Projects, lida!.Projects);
        Assert.Equal(nova, lida with { Projects = nova.Projects });
        Assert.Null(await _sessoes.GetAsync(cookie + "x", default));
    }

    [Fact]
    public async Task Sessao_apagada_nao_volta_ao_ser_salva()
    {
        var cookie = await _sessoes.CreateAsync(Nova(), default);
        var sessao = (await _sessoes.GetAsync(cookie, default))!;

        Assert.True(await _sessoes.SaveAsync(cookie, sessao with { Name = "Outro nome" }, default));
        Assert.Equal("Outro nome", (await _sessoes.GetAsync(cookie, default))!.Name);

        await _sessoes.DeleteAsync(cookie, default);
        Assert.False(await _sessoes.SaveAsync(cookie, sessao, default));
        Assert.Null(await _sessoes.GetAsync(cookie, default));
        Assert.False(await _redis.GetDatabase().KeyExistsAsync(Chave(cookie)));
    }

    [Fact]
    public async Task Sessao_vence_com_7_dias_sem_uso_ou_30_no_total()
    {
        var cookie = await _sessoes.CreateAsync(Nova(), default);
        Assert.InRange(await PrazoAsync(cookie), TimeSpan.FromDays(6.99), TimeSpan.FromDays(7));

        // Usar renova o prazo.
        await _redis.GetDatabase().KeyExpireAsync(Chave(cookie), TimeSpan.FromHours(1));
        Assert.NotNull(await _sessoes.GetAsync(cookie, default));
        Assert.InRange(await PrazoAsync(cookie), TimeSpan.FromDays(6.99), TimeSpan.FromDays(7));

        // Perto dos 30 dias, só até eles; salvar também não estica.
        _relogio.Advance(TimeSpan.FromDays(29));
        var sessao = await _sessoes.GetAsync(cookie, default);
        Assert.InRange(await PrazoAsync(cookie), TimeSpan.FromHours(23.9), TimeSpan.FromDays(1));
        await _sessoes.SaveAsync(cookie, sessao!, default);
        Assert.InRange(await PrazoAsync(cookie), TimeSpan.FromHours(23.9), TimeSpan.FromDays(1));

        _relogio.Advance(TimeSpan.FromDays(1));
        Assert.False(await _sessoes.SaveAsync(cookie, sessao!, default));
        Assert.Null(await _sessoes.GetAsync(cookie, default));
    }

    [Fact]
    public async Task Sessao_ilegivel_vale_como_ausente()
    {
        var cookie = await _sessoes.CreateAsync(Nova(), default);
        foreach (var valor in new[] { "{", "null", "{\"Email\":\"x\"}" })
        {
            await _redis.GetDatabase().StringSetAsync(Chave(cookie), valor);
            Assert.Null(await _sessoes.GetAsync(cookie, default));
        }
    }
}
