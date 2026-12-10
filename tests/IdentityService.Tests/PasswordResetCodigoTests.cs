using IdentityService.Modules.M01Login;
using IdentityService.Modules.M01Login.PasswordReset;
using IdentityService.Tests.Fixtures;
using StackExchange.Redis;
using Xunit;

namespace IdentityService.Tests;

/// <summary>NEW-13 (ADR-18 §2.4): gerador e normalização do código (T-004), sem infraestrutura.</summary>
[Trait("Fase", "NEW13")]
public class PasswordResetCodigoUnitTests
{
    [Fact]
    public void AC_004_1_Codigo_OitoCaracteresDoAlfabetoSemAmbiguas_FormatoXXXXdashXXXX()
    {
        Assert.Equal(32, PasswordResetCode.Alphabet.Length);
        Assert.Equal(32, PasswordResetCode.Alphabet.Distinct().Count());
        foreach (var ambigua in "ILOU")
        {
            Assert.DoesNotContain(ambigua, PasswordResetCode.Alphabet);
        }

        var vistos = new HashSet<string>();
        for (var i = 0; i < 2000; i++)
        {
            var code = PasswordResetCode.Generate();
            Assert.Equal(8, code.Length);
            Assert.All(code, c => Assert.Contains(c, PasswordResetCode.Alphabet));
            vistos.Add(code);

            var formatado = PasswordResetCode.Format(code);
            Assert.Matches("^[0-9A-HJKMNP-TV-Z]{4}-[0-9A-HJKMNP-TV-Z]{4}$", formatado);
        }

        // Aleatório: 2000 sorteios de 40 bits não repetem, e todos os 32 símbolos aparecem.
        Assert.Equal(2000, vistos.Count);
        Assert.Equal(32, vistos.SelectMany(c => c).Distinct().Count());

        // Normalização: hífen, espaços, minúsculas, O→0 e I/L→1 chegam ao mesmo código.
        Assert.True(PasswordResetCode.TryNormalize("AB1C-0DEF", out var esperado));
        foreach (var entrada in new[] { "ab1c0def", " AB1C 0DEF ", "abIc-ODEF", "ABLC-oDEF", "a-b-1-c-0-d-e-f" })
        {
            Assert.True(PasswordResetCode.TryNormalize(entrada, out var normalizado), entrada);
            Assert.Equal(esperado, normalizado);
        }

        // Formato inválido conta como código errado.
        foreach (var invalida in new string?[] { null, "", "ABC", "ABCD-EFGH-J", "ABCU-EFGH", "ABC*-EFGH", new string('A', 100) })
        {
            Assert.False(PasswordResetCode.TryNormalize(invalida, out _), invalida);
        }

        // fp: 16 hexadecimais, muda com o hash da senha.
        var fp = PasswordResetCode.Fingerprint("$argon2id$hash-a");
        Assert.Matches("^[0-9a-f]{16}$", fp);
        Assert.NotEqual(fp, PasswordResetCode.Fingerprint("$argon2id$hash-b"));
    }
}

/// <summary>NEW-13 (ADR-18 §2.4 e §2.6): o código no Redis real do contêiner (T-004).</summary>
[Trait("Fase", "NEW13")]
[Collection("SharedContainers")]
public class PasswordResetCodigoTests
{
    private readonly TestcontainersFixture _fixture;
    private readonly PasswordResetCodes _codes = new(new PasswordHasher());

    public PasswordResetCodigoTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    private async Task<(IConnectionMultiplexer Redis, RedisPasswordResetCodeStore Store)> StoreAsync()
    {
        var redis = await ConnectionMultiplexer.ConnectAsync(_fixture.GetRedisConnectionString());
        return (redis, new RedisPasswordResetCodeStore(redis));
    }

    private static string NewPasswordHash() => new PasswordHasher().HashPassword("Senha#Teste-" + Guid.NewGuid().ToString("N"));

    [Fact(Timeout = 60000)]
    public async Task AC_004_2_Gravacao_SoOHashLento_NuncaOCodigoEmClaro()
    {
        var (redis, store) = await StoreAsync();
        await using var _ = redis as IAsyncDisposable ?? throw new InvalidOperationException();
        var userId = Guid.NewGuid();
        var code = PasswordResetCode.Generate();
        var passwordHash = NewPasswordHash();

        await store.StoreAsync(userId, _codes.Protect(code, passwordHash), TimeSpan.FromMinutes(30));

        var raw = (string?)await redis.GetDatabase().StringGetAsync(RedisPasswordResetCodeStore.CodeKey(userId));
        Assert.NotNull(raw);
        Assert.DoesNotContain(code, raw);
        Assert.DoesNotContain(PasswordResetCode.Format(code), raw);
        Assert.StartsWith("$argon2id$v=19$m=19456,t=2,p=1$", raw); // hash lento, os mesmos parâmetros da senha
        Assert.EndsWith("|" + PasswordResetCode.Fingerprint(passwordHash), raw);
        Assert.Equal("0", (string?)await redis.GetDatabase().StringGetAsync(RedisPasswordResetCodeStore.AttemptsKey(userId)));

        // O valor guardado confere com o código certo e não com outro.
        var stored = await store.ReadAsync(userId);
        Assert.True(_codes.Matches(stored!, code, passwordHash));
        Assert.False(_codes.Matches(stored!, PasswordResetCode.Generate(), passwordHash));
    }

    [Fact(Timeout = 60000)]
    public async Task AC_004_3_UsoUnico_DoisConsumosSimultaneos_SoUmVence()
    {
        var (redis, store) = await StoreAsync();
        await using var _ = redis as IAsyncDisposable ?? throw new InvalidOperationException();
        var userId = Guid.NewGuid();
        await store.StoreAsync(userId, _codes.Protect(PasswordResetCode.Generate(), NewPasswordHash()), TimeSpan.FromMinutes(30));
        var lido = (await store.ReadAsync(userId))!;

        var resultados = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => store.ConsumeAsync(userId, lido)));

        Assert.Equal(1, resultados.Count(r => r));
        Assert.Null(await store.ReadAsync(userId));
        Assert.False(await redis.GetDatabase().KeyExistsAsync(RedisPasswordResetCodeStore.AttemptsKey(userId)));
        Assert.False(await store.ConsumeAsync(userId, lido)); // segundo uso
    }

    [Fact(Timeout = 60000)]
    public async Task AC_004_4_PrazoVencido_CodigoSaiDoRedisSemRotina()
    {
        var (redis, store) = await StoreAsync();
        await using var _ = redis as IAsyncDisposable ?? throw new InvalidOperationException();
        var userId = Guid.NewGuid();
        await store.StoreAsync(userId, _codes.Protect(PasswordResetCode.Generate(), NewPasswordHash()), TimeSpan.FromMilliseconds(800));

        var ttl = await redis.GetDatabase().KeyTimeToLiveAsync(RedisPasswordResetCodeStore.CodeKey(userId));
        Assert.NotNull(ttl);
        Assert.NotNull(await redis.GetDatabase().KeyTimeToLiveAsync(RedisPasswordResetCodeStore.AttemptsKey(userId)));

        await Task.Delay(1500);

        Assert.Null(await store.ReadAsync(userId));
        Assert.False(await redis.GetDatabase().KeyExistsAsync(RedisPasswordResetCodeStore.CodeKey(userId)));
        Assert.False(await redis.GetDatabase().KeyExistsAsync(RedisPasswordResetCodeStore.AttemptsKey(userId)));
        Assert.Equal(PasswordResetAttempt.NoCode, (await store.RegisterAttemptAsync(userId, 5)).Result);

        // O TTL de produção é o da configuração (30 min por padrão).
        Assert.Equal(TimeSpan.FromMinutes(30), PasswordResetSettings.Resolve(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()).CodeTtl);
    }

    [Fact(Timeout = 60000)]
    public async Task AC_004_5_NovoPedido_InvalidaOAnteriorEZeraAsTentativas()
    {
        var (redis, store) = await StoreAsync();
        await using var _ = redis as IAsyncDisposable ?? throw new InvalidOperationException();
        var userId = Guid.NewGuid();
        var passwordHash = NewPasswordHash();
        var primeiro = PasswordResetCode.Generate();
        await store.StoreAsync(userId, _codes.Protect(primeiro, passwordHash), TimeSpan.FromMinutes(30));
        await store.RegisterAttemptAsync(userId, 5);
        await store.RegisterAttemptAsync(userId, 5);
        var lidoAntigo = (await store.ReadAsync(userId))!;

        var segundo = PasswordResetCode.Generate();
        await store.StoreAsync(userId, _codes.Protect(segundo, passwordHash), TimeSpan.FromMinutes(30));

        var atual = (await store.ReadAsync(userId))!;
        Assert.False(_codes.Matches(atual, primeiro, passwordHash));
        Assert.True(_codes.Matches(atual, segundo, passwordHash));
        Assert.Equal("0", (string?)await redis.GetDatabase().StringGetAsync(RedisPasswordResetCodeStore.AttemptsKey(userId)));
        Assert.Equal((PasswordResetAttempt.Allowed, 1L), await store.RegisterAttemptAsync(userId, 5));
        // O valor lido antes da substituição não consome o código novo.
        Assert.False(await store.ConsumeAsync(userId, lidoAntigo));
        Assert.NotNull(await store.ReadAsync(userId));
    }

    [Fact(Timeout = 60000)]
    public async Task AC_004_6_CodigoDeUmUsuario_NaoServeParaOutro()
    {
        var (redis, store) = await StoreAsync();
        await using var _ = redis as IAsyncDisposable ?? throw new InvalidOperationException();
        var dono = Guid.NewGuid();
        var outro = Guid.NewGuid();
        var hashDono = NewPasswordHash();
        var hashOutro = NewPasswordHash();
        var codigoDono = PasswordResetCode.Generate();
        await store.StoreAsync(dono, _codes.Protect(codigoDono, hashDono), TimeSpan.FromMinutes(30));

        // A chave é por user_id: o outro não tem código.
        Assert.Null(await store.ReadAsync(outro));
        Assert.Equal(PasswordResetAttempt.NoCode, (await store.RegisterAttemptAsync(outro, 5)).Result);

        // Mesmo com um código próprio, o do dono não confere no outro.
        await store.StoreAsync(outro, _codes.Protect(PasswordResetCode.Generate(), hashOutro), TimeSpan.FromMinutes(30));
        Assert.False(_codes.Matches((await store.ReadAsync(outro))!, codigoDono, hashOutro));
        Assert.True(_codes.Matches((await store.ReadAsync(dono))!, codigoDono, hashDono));
    }

    [Fact(Timeout = 60000)]
    public async Task AC_004_7_SenhaTrocadaPorOutroCaminho_InvalidaOCodigo()
    {
        var (redis, store) = await StoreAsync();
        await using var _ = redis as IAsyncDisposable ?? throw new InvalidOperationException();
        var userId = Guid.NewGuid();
        var hashNoPedido = NewPasswordHash();
        var code = PasswordResetCode.Generate();
        await store.StoreAsync(userId, _codes.Protect(code, hashNoPedido), TimeSpan.FromMinutes(30));
        var stored = (await store.ReadAsync(userId))!;

        Assert.True(_codes.Matches(stored, code, hashNoPedido));

        // EP-16 ou outra redefinição trocou o hash da senha: o fp não bate e o código certo deixa de valer.
        var hashNovo = NewPasswordHash();
        Assert.False(_codes.Matches(stored, code, hashNovo));
    }

    [Fact(Timeout = 60000)]
    public async Task AC_003_9_QuintaTentativaErrada_InvalidaOCodigo()
    {
        var (redis, store) = await StoreAsync();
        await using var _ = redis as IAsyncDisposable ?? throw new InvalidOperationException();
        var userId = Guid.NewGuid();
        var passwordHash = NewPasswordHash();
        var code = PasswordResetCode.Generate();
        await store.StoreAsync(userId, _codes.Protect(code, passwordHash), TimeSpan.FromMinutes(30));
        const int max = 5;

        // O contador é por conta (chave por user_id), sem IP: palpites de IPs diferentes somam igual.
        for (var palpite = 1; palpite <= max; palpite++)
        {
            var (result, attempt) = await store.RegisterAttemptAsync(userId, max);
            Assert.Equal(PasswordResetAttempt.Allowed, result);
            Assert.Equal(palpite, attempt);

            var lido = (await store.ReadAsync(userId))!;
            Assert.False(_codes.Matches(lido, PasswordResetCode.Generate(), passwordHash));
            if (attempt >= max)
            {
                // A quinta errada apaga o código (o chamador do EP-25 faz isto).
                Assert.True(await store.ConsumeAsync(userId, lido));
            }
        }

        Assert.Null(await store.ReadAsync(userId));
        Assert.Equal(PasswordResetAttempt.NoCode, (await store.RegisterAttemptAsync(userId, max)).Result);

        // Rajada simultânea: além do máximo, o próprio script apaga o código.
        await store.StoreAsync(userId, _codes.Protect(code, passwordHash), TimeSpan.FromMinutes(30));
        var rajada = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => store.RegisterAttemptAsync(userId, max)));
        Assert.Equal(max, rajada.Count(r => r.Result == PasswordResetAttempt.Allowed));
        Assert.Contains(rajada, r => r.Result == PasswordResetAttempt.Exceeded);
        Assert.Null(await store.ReadAsync(userId));
    }
}
