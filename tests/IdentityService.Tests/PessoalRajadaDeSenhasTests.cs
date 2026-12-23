using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text.Json;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M01Login.PasswordReset;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IdentityService.Tests;

/// <summary>
/// Cada Argon2 ocupa 19 MB: as rotas que o calculam dividem quatro vagas e uma fila curta (ADR-27 §2.9), para uma rajada de
/// logins não derrubar quem já entrou.
/// </summary>
[Collection("SharedContainers")]
public sealed class PessoalRajadaDeSenhasTests(TestcontainersFixture fixture)
{
    // As que calculam sempre e as que só calculam em alguns casos: alvo administrador, senha temporária certa, código certo.
    private static readonly string[] RotasComArgon2 =
    [
        "DELETE /api/v1/auth/me/mfa", "DELETE /api/v1/users/{user_id}/mfa", "PATCH /api/v1/users/{user_id}/status",
        "POST /api/v1/auth/change-password", "POST /api/v1/auth/invite/accept", "POST /api/v1/auth/login",
        "POST /api/v1/auth/me/mfa/enroll", "POST /api/v1/auth/me/mfa/recovery-codes", "POST /api/v1/auth/password-reset/confirm",
        "POST /api/v1/users", "POST /api/v1/users/{user_id}/anonymize", "POST /api/v1/users/{user_id}/email-change",
        "POST /api/v1/users/{user_id}/email-change/confirm", "POST /api/v1/users/{user_id}/invite",
        "POST /api/v1/users/{user_id}/restore", "POST /api/v1/users/{user_id}/temporary-password", "POST /api/v1/users/{user_id}/unlock",
    ];

    private const string Email = "dentro@example.test", Senha = "SenhaDaRajada#2026";
    private static readonly string Hash = new PasswordHasher().HashPassword(Senha);

    private WebApplicationFactory<Program> CreateFactory(IPasswordHasher? hasher = null, Func<string, Task>? beforeRead = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("DB_CONNECTION_STRING", fixture.GetConnectionString());
            builder.UseSetting("REDIS_CONNECTION_STRING", fixture.GetRedisConnectionString());
            builder.ConfigureTestServices(s =>
            {
                s.AddSingleton<ISigningKey>(new TestSigningKey("key-2026-01"));
                if (hasher != null)
                    s.AddSingleton(hasher);
                if (beforeRead != null)
                    s.ConfigureDbContext<IdentityDbContext>(o => o.AddInterceptors(new BeforeRead(beforeRead)));
            });
        });

    [Fact]
    public async Task Toda_rota_que_calcula_Argon2_tem_o_limite_e_nenhuma_outra()
    {
        await using var factory = CreateFactory();
        var (calculam, limitadas) = (new List<string>(), new List<string>());
        foreach (var endpoint in factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>())
        {
            var rotas = (endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["*"]).Select(m => $"{m} {endpoint.RoutePattern.RawText}").ToList();
            if (Alcanca(endpoint.Metadata.GetRequiredMetadata<MethodInfo>()))
                calculam.AddRange(rotas);
            if (endpoint.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName == HashLimit.Policy)
                limitadas.AddRange(rotas);
        }

        Assert.Equal(RotasComArgon2, calculam.Order(StringComparer.Ordinal)); // o detector vê as que se conhecem
        Assert.Equal(calculam.Order(StringComparer.Ordinal), limitadas.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Contrato_lista_o_503_da_fila_nas_mesmas_rotas_e_o_de_dependencia_no_refresh()
    {
        await using var factory = CreateFactory();
        var doc = await factory.CreateClient().GetFromJsonAsync<JsonElement>("/openapi.json");
        string? Indisponivel(string rota) =>
            doc.GetProperty("paths").GetProperty(rota.Split(' ')[1]).GetProperty(rota.Split(' ')[0].ToLowerInvariant()).GetProperty("responses")
                .TryGetProperty("503", out var resposta) ? resposta.GetProperty("description").GetString() : null;

        Assert.All(RotasComArgon2, rota => Assert.Contains("`ERR-SYS-002`", Indisponivel(rota)));
        Assert.All(RotasComArgon2, rota => Assert.Contains("`Retry-After`", Indisponivel(rota)));
        Assert.Contains("`ERR-SYS-002`", Indisponivel("POST /api/v1/auth/refresh"));
    }

    [Fact(Timeout = 120000)]
    public async Task Com_o_limite_cheio_quem_ja_entrou_segue_e_o_excedente_recebe_503_na_hora()
    {
        await fixture.CleanDatabaseAsync();
        await using (var db = fixture.CreateDbContext())
        {
            var now = DateTimeOffset.UtcNow;
            db.UserAccounts.Add(new UserAccount { Id = Guid.NewGuid(), Email = Email, PasswordHash = Hash, Name = "Dentro", CreatedAt = now, UpdatedAt = now });
            await db.SaveChangesAsync();
        }

        var hasher = new HasherPreso();
        var procuradas = 0;
        await using var factory = CreateFactory(hasher, sql =>
        {
            if (sql.Contains("u.email ="))
                Interlocked.Increment(ref procuradas);
            return Task.CompletedTask;
        });
        using var solta = hasher; // se o teste falhar no meio, o serviço ainda consegue encerrar
        var client = factory.CreateClient();
        Task<HttpResponseMessage> Entrar(string email, string senha) =>
            client.PostAsJsonAsync("/api/v1/auth/login", new { email, password = senha });

        var entrou = await (await Entrar(Email, Senha)).Content.ReadFromJsonAsync<JsonElement>();
        procuradas = 0;
        hasher.Prender();

        const int cabem = HashLimit.Permits + HashLimit.Queue;
        var rajada = Enumerable.Range(0, cabem + 10).Select(i => Entrar($"x{i}@example.test", "SenhaErrada#123")).ToList();
        // Só as que sobram terminam com o limite preso.
        var recusadas = new List<Task<HttpResponseMessage>>();
        while (recusadas.Count < 10)
        {
            var pronta = await Task.WhenAny(rajada).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(rajada.Remove(pronta));
            recusadas.Add(pronta);
        }

        foreach (var recusada in await Task.WhenAll(recusadas))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, recusada.StatusCode);
            Assert.Equal(HashLimit.RetryAfterSeconds, recusada.Headers.RetryAfter?.Delta?.TotalSeconds);
            var problem = await recusada.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("ERR-SYS-002", problem.GetProperty("code").GetString());
        }

        // Quem já entrou não passa pela fila.
        var meus = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/me/projects");
        meus.Headers.Authorization = new AuthenticationHeaderValue("Bearer", entrou.GetProperty("access_token").GetString());
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(meus).WaitAsync(TimeSpan.FromSeconds(10))).StatusCode);
        var renovado = await client.PostAsJsonAsync("/api/v1/auth/refresh", new { refresh_token = entrou.GetProperty("refresh_token").GetString() })
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.OK, renovado.StatusCode);

        // Quem espera ainda não tocou no banco.
        Assert.True(SpinWait.SpinUntil(() => hasher.Presos == HashLimit.Permits, TimeSpan.FromSeconds(10)));
        Assert.Equal(HashLimit.Permits, procuradas);
        Assert.Equal(cabem, rajada.Count);
        Assert.DoesNotContain(rajada, r => r.IsCompleted);

        hasher.Soltar();
        Assert.All(await Task.WhenAll(rajada), r => Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode));
        Assert.Equal(HashLimit.Permits, hasher.Maximo);
    }

    /// <summary>Segura cada conferência até o teste soltar e conta quantas houve ao mesmo tempo. Nada de Argon2 de verdade.</summary>
    private sealed class HasherPreso : IPasswordHasher, IDisposable
    {
        private readonly ManualResetEventSlim _solto = new(true);
        private int _presos, _maximo;
        public int Presos => Volatile.Read(ref _presos);
        public int Maximo => Volatile.Read(ref _maximo);
        public void Prender() => _solto.Reset();
        public void Soltar() => _solto.Set();
        public void Dispose() => Soltar();
        public string HashPassword(string password) => throw new NotSupportedException();

        public bool VerifyPassword(string password, string hash)
        {
            VerifyPasswordDummy(password);
            return password == Senha;
        }

        public void VerifyPasswordDummy(string password)
        {
            var agora = Interlocked.Increment(ref _presos);
            for (var antes = Maximo; agora > antes && Interlocked.CompareExchange(ref _maximo, agora, antes) != antes; antes = Maximo) { }
            _solto.Wait();
            Interlocked.Decrement(ref _presos);
        }
    }

    // ---- que rotas chegam ao Argon2, pelo código compilado ----

    private static readonly Type[] Tipos = typeof(Program).Assembly.GetTypes();
    private static readonly Dictionary<short, OpCode> Instrucoes = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => (OpCode)f.GetValue(null)!).ToDictionary(o => o.Value);

    /// <summary>Segue as chamadas do handler dentro do serviço até o <see cref="IPasswordHasher"/>. Interface vale por todas as implementações.</summary>
    private static bool Alcanca(MethodBase handler)
    {
        var (vistos, fila) = (new HashSet<MethodBase> { handler }, new Queue<MethodBase>([handler]));
        while (fila.TryDequeue(out var metodo))
        {
            if (metodo.DeclaringType == typeof(IPasswordHasher))
                return true;
            foreach (var seguinte in Chamadas(metodo).Where(m => m.DeclaringType?.Assembly == typeof(Program).Assembly && vistos.Add(m)))
                fila.Enqueue(seguinte);
        }

        return false;
    }

    private static IEnumerable<MethodBase> Chamadas(MethodBase metodo)
    {
        // O corpo de um método assíncrono está no MoveNext da máquina de estados dele.
        if (metodo.GetCustomAttribute<StateMachineAttribute>() is { } maquina)
            yield return maquina.StateMachineType.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;

        if (metodo is MethodInfo { IsAbstract: true, DeclaringType: { IsInterface: true } contrato })
        {
            foreach (var tipo in Tipos.Where(t => t is { IsAbstract: false, IsInterface: false, IsGenericTypeDefinition: false } && contrato.IsAssignableFrom(t)))
            {
                var mapa = tipo.GetInterfaceMap(contrato);
                yield return mapa.TargetMethods[Array.IndexOf(mapa.InterfaceMethods, metodo)];
            }
        }

        var il = metodo.GetMethodBody()?.GetILAsByteArray() ?? [];
        for (var i = 0; i < il.Length;)
        {
            var codigo = il[i] == 0xFE ? Instrucoes[(short)(0xFE00 | il[i + 1])] : Instrucoes[il[i]];
            i += codigo.Size;
            if (codigo.OperandType is OperandType.InlineMethod or OperandType.InlineTok)
            {
                var membro = metodo.Module.ResolveMember(BitConverter.ToInt32(il, i),
                    metodo.DeclaringType!.IsGenericType ? metodo.DeclaringType.GetGenericArguments() : null, metodo.IsGenericMethod ? metodo.GetGenericArguments() : null);
                if (membro is MethodBase chamado)
                    yield return chamado;
            }

            i += codigo.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, i),
                _ => 4
            };
        }
    }
}
