using System.Collections.Concurrent;
using IdentityService.Modules.M01Login.PasswordReset;
using IdentityService.Tests.Fixtures;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;
using Xunit;

namespace IdentityService.Tests;

/// <summary>NEW-13 (ADR-18 §2.3): limites de pedido e de redefinição no Redis real do contêiner (T-005).</summary>
[Trait("Fase", "NEW13")]
[Collection("SharedContainers")]
public class PasswordResetLimitesTests
{
    private readonly TestcontainersFixture _fixture;

    public PasswordResetLimitesTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    private sealed class CaptureLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<string> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Enqueue(formatter(state, exception));
    }

    // Padrões do ADR, com o teto global alto para os testes que não tratam dele (a chave global é compartilhada).
    private static PasswordResetSettings Settings(params (string Key, string Value)[] values) =>
        PasswordResetSettings.Resolve(new ConfigurationBuilder()
            .AddInMemoryCollection(new[] { (PasswordResetSettings.LimitGlobalVariable, "100000") }.Concat(values)
                .GroupBy(v => v.Item1)
                .ToDictionary(g => g.Key, g => (string?)g.Last().Item2))
            .Build());

    private async Task<(ConnectionMultiplexer Redis, RedisPasswordResetLimiter Limiter, CaptureLogger<RedisPasswordResetLimiter> Log)> CreateAsync(
        PasswordResetSettings? settings = null, PasswordResetLimitWindows? windows = null)
    {
        var redis = await ConnectionMultiplexer.ConnectAsync(_fixture.GetRedisConnectionString());
        var log = new CaptureLogger<RedisPasswordResetLimiter>();
        return (redis, new RedisPasswordResetLimiter(redis, settings ?? Settings(), log, windows), log);
    }

    private static string NewEmail() => $"pessoa.{Guid.NewGuid():N}@example.test";
    private static string NewIp() => SegundoFator.NovoIp(); // origem nova: a cota vale pelo prefixo /48

    [Fact(Timeout = 60000)]
    public async Task AC_003_1_MesmoEmail_TresPorHora_QuartoLimitado()
    {
        var (redis, limiter, _) = await CreateAsync();
        await using var _r = redis;
        var email = NewEmail();

        for (var i = 0; i < 3; i++)
        {
            Assert.True(await limiter.TryRequestAsync(email, NewIp()));
        }

        Assert.False(await limiter.TryRequestAsync(email, NewIp()));
        Assert.False(await limiter.TryRequestAsync(email, NewIp()));
        Assert.True(await limiter.TryRequestAsync(NewEmail(), NewIp())); // outro e-mail segue
    }

    [Fact(Timeout = 60000)]
    public async Task AC_003_2_MesmoIp_DezPorHora_DecimoPrimeiroLimitado()
    {
        var (redis, limiter, _) = await CreateAsync();
        await using var _r = redis;
        var ip = NewIp();

        for (var i = 0; i < 10; i++)
        {
            Assert.True(await limiter.TryRequestAsync(NewEmail(), ip));
        }

        Assert.False(await limiter.TryRequestAsync(NewEmail(), ip));
        Assert.True(await limiter.TryRequestAsync(NewEmail(), NewIp()));
    }

    [Fact(Timeout = 60000)]
    public async Task AC_003_3_LimiteEstourado_SemSinalAlemDeFalso()
    {
        var (redis, limiter, log) = await CreateAsync();
        await using var _r = redis;
        var email = NewEmail();
        for (var i = 0; i < 3; i++)
        {
            await limiter.TryRequestAsync(email, NewIp());
        }

        // O limitador só devolve "limitado" (falso): sem exceção, sem tempo de espera, sem nada para a resposta.
        var ex = await Record.ExceptionAsync(() => limiter.TryRequestAsync(email, NewIp()));
        Assert.Null(ex);
        Assert.False(await limiter.TryRequestAsync(email, NewIp()));
        Assert.Equal(typeof(Task<bool>), typeof(IPasswordResetLimiter).GetMethod(nameof(IPasswordResetLimiter.TryRequestAsync))!.ReturnType);
        Assert.Empty(log.Entries);
    }

    [Fact(Timeout = 60000)]
    public async Task AC_003_4_FimDaJanela_VoltaAAceitarEmailEIp()
    {
        var janela = new PasswordResetLimitWindows(TimeSpan.FromMilliseconds(900), TimeSpan.FromMilliseconds(900));
        var (redis, limiter, _) = await CreateAsync(windows: janela);
        await using var _r = redis;
        var email = NewEmail();
        var ip = NewIp();

        for (var i = 0; i < 3; i++)
        {
            Assert.True(await limiter.TryRequestAsync(email, NewIp()));
        }

        for (var i = 0; i < 10; i++)
        {
            await limiter.TryRequestAsync(NewEmail(), ip);
        }

        Assert.False(await limiter.TryRequestAsync(email, NewIp()));
        Assert.False(await limiter.TryRequestAsync(NewEmail(), ip));

        await Task.Delay(1500);

        Assert.True(await limiter.TryRequestAsync(email, NewIp()));
        Assert.True(await limiter.TryRequestAsync(NewEmail(), ip));
    }

    [Fact(Timeout = 60000)]
    public async Task AC_003_5_Contador_EmailSoComoHash_ExpiraComAJanela()
    {
        var (redis, limiter, _) = await CreateAsync();
        await using var _r = redis;
        var email = NewEmail();
        var ip = NewIp();
        await limiter.TryRequestAsync(email, ip);

        var db = redis.GetDatabase();
        var chave = RedisPasswordResetLimiter.EmailKey(email);
        Assert.Matches("^pwreset:rl:email:[0-9a-f]{64}$", chave);
        Assert.DoesNotContain(email, chave);
        Assert.DoesNotContain(email.Split('@')[0], chave);
        Assert.Equal("1", (string?)await db.StringGetAsync(chave));

        foreach (var key in new[] { chave, RedisPasswordResetLimiter.IpKey(ip) })
        {
            var ttl = await db.KeyTimeToLiveAsync(key);
            Assert.NotNull(ttl);
            Assert.True(ttl > TimeSpan.FromMinutes(59) && ttl <= TimeSpan.FromHours(1), $"{key}: {ttl}");
        }

        // Nenhuma chave do limitador guarda o e-mail em claro.
        var server = redis.GetServer(redis.GetEndPoints()[0]);
        await foreach (var key in server.KeysAsync(pattern: "pwreset:rl:*"))
        {
            Assert.DoesNotContain(email, key.ToString());
            Assert.DoesNotContain(email, (string?)await db.StringGetAsync(key) ?? "");
        }
    }

    [Fact(Timeout = 60000)]
    public async Task AC_003_6_EmailSemConta_ContaIgualAoDeContaExistente()
    {
        var (redis, limiter, _) = await CreateAsync();
        await using var _r = redis;

        // O limitador não consulta contas: os dois e-mails têm exatamente o mesmo tratamento.
        var resultados = new List<string>();
        foreach (var email in new[] { "conta.existente." + Guid.NewGuid().ToString("N") + "@example.test", "sem.conta." + Guid.NewGuid().ToString("N") + "@example.test" })
        {
            var seq = new List<bool>();
            for (var i = 0; i < 4; i++)
            {
                seq.Add(await limiter.TryRequestAsync(email, NewIp()));
            }

            resultados.Add(string.Join(",", seq));
        }

        Assert.Equal("True,True,True,False", resultados[0]);
        Assert.Equal(resultados[0], resultados[1]);
    }

    [Fact(Timeout = 60000)]
    public async Task AC_003_7_RedefinicaoPorIp_VintePorQuinzeMinutos()
    {
        var (redis, limiter, _) = await CreateAsync();
        await using var _r = redis;
        var ip = NewIp();

        for (var i = 0; i < 20; i++)
        {
            Assert.True(await limiter.TryConfirmAsync(ip));
        }

        Assert.False(await limiter.TryConfirmAsync(ip));
        Assert.True(await limiter.TryConfirmAsync(NewIp()));

        var ttl = await redis.GetDatabase().KeyTimeToLiveAsync(RedisPasswordResetLimiter.ConfirmIpKey(ip));
        Assert.True(ttl > TimeSpan.FromMinutes(14) && ttl <= TimeSpan.FromMinutes(15), $"{ttl}");

        // A contagem da redefinição é separada da dos pedidos do mesmo IP.
        Assert.True(await limiter.TryRequestAsync(NewEmail(), ip));
    }

    [Theory(Timeout = 60000)]
    [InlineData("2001:db8:5:2::1", "2001:db8:5:ffff:ffff:ffff:ffff:ffff", "2001:db8:6:2::1")]
    [InlineData("::ffff:192.0.2.85", "192.0.2.85", "::ffff:192.0.2.86")]
    public async Task T012a_LimitesPorIp_ValemParaAOrigemInteira(string first, string second, string other)
    {
        var (redis, limiter, _) = await CreateAsync();
        await using var _r = redis;

        foreach (var (limit, tryAsync) in new (int, Func<string, Task<bool>>)[] { (10, ip => limiter.TryRequestAsync(NewEmail(), ip)), (20, ip => limiter.TryConfirmAsync(ip)) })
        {
            for (var i = 0; i < limit; i++)
            {
                Assert.True(await tryAsync(i % 2 == 0 ? first : second));
            }

            Assert.False(await tryAsync(first));
            Assert.False(await tryAsync(second));
            Assert.True(await tryAsync(other));
        }
    }

    [Fact(Timeout = 60000)]
    public async Task AC_003_8_RedisIndisponivel_LimitadoSemLancar()
    {
        // Porta sem Redis: toda operação falha.
        await using var semRedis = await ConnectionMultiplexer.ConnectAsync("127.0.0.1:1,abortConnect=false,connectTimeout=300,syncTimeout=300,asyncTimeout=300");
        var log = new CaptureLogger<RedisPasswordResetLimiter>();
        var limiter = new RedisPasswordResetLimiter(semRedis, Settings(), log);
        var email = NewEmail();

        Assert.False(await limiter.TryRequestAsync(email, NewIp()));
        Assert.False(await limiter.TryConfirmAsync(NewIp()));
        Assert.NotEmpty(log.Entries);
        Assert.All(log.Entries, e => Assert.DoesNotContain(email, e));
    }

    [Fact(Timeout = 60000)]
    public async Task T005_PedidoRecusado_NaoGastaOTetoGlobalNemOEmailDaVitima()
    {
        var (redis, limiter, _) = await CreateAsync();
        await using var _r = redis;
        var db = redis.GetDatabase();
        await db.KeyDeleteAsync(RedisPasswordResetLimiter.GlobalKey);
        try
        {
            // Uma origem só manda 50 pedidos, para e-mails diferentes e para o da vítima: passa 10 (limite por IP).
            var ip = NewIp();
            var vitima = NewEmail();
            var permitidos = 0;
            for (var i = 0; i < 50; i++)
            {
                if (await limiter.TryRequestAsync(i < 10 ? NewEmail() : vitima, ip))
                {
                    permitidos++;
                }
            }

            Assert.Equal(10, permitidos);
            // O global contou só os 10 aceitos, e o e-mail da vítima não foi gasto pelos pedidos barrados pelo IP.
            Assert.Equal("10", (string?)await db.StringGetAsync(RedisPasswordResetLimiter.GlobalKey));
            Assert.False(await db.KeyExistsAsync(RedisPasswordResetLimiter.EmailKey(vitima)));

            // Outro e-mail e outro IP seguem permitidos, e a vítima ainda tem os seus 3 pedidos.
            Assert.True(await limiter.TryRequestAsync(NewEmail(), NewIp()));
            for (var i = 0; i < 3; i++)
            {
                Assert.True(await limiter.TryRequestAsync(vitima, NewIp()));
            }

            // E-mail acima do limite (de IPs diferentes) também não gasta o global.
            Assert.Equal("14", (string?)await db.StringGetAsync(RedisPasswordResetLimiter.GlobalKey));
            for (var i = 0; i < 20; i++)
            {
                Assert.False(await limiter.TryRequestAsync(vitima, NewIp()));
            }

            Assert.Equal("14", (string?)await db.StringGetAsync(RedisPasswordResetLimiter.GlobalKey));
        }
        finally
        {
            await db.KeyDeleteAsync(RedisPasswordResetLimiter.GlobalKey);
        }
    }

    [Fact(Timeout = 60000)]
    public async Task T005_TetoGlobal_LimitaQualquerEmailEIp()
    {
        var (redis, limiter, _) = await CreateAsync(Settings((PasswordResetSettings.LimitGlobalVariable, "5")));
        await using var _r = redis;
        await redis.GetDatabase().KeyDeleteAsync(RedisPasswordResetLimiter.GlobalKey);
        try
        {
            for (var i = 0; i < 5; i++)
            {
                Assert.True(await limiter.TryRequestAsync(NewEmail(), NewIp()));
            }

            Assert.False(await limiter.TryRequestAsync(NewEmail(), NewIp()));
            Assert.Equal(200, PasswordResetSettings.Resolve(new ConfigurationBuilder().Build()).LimitGlobal); // padrão do ADR
        }
        finally
        {
            await redis.GetDatabase().KeyDeleteAsync(RedisPasswordResetLimiter.GlobalKey);
        }
    }
}
