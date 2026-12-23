using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using IdentityService.Modules.M01Login.SegundoFator;
using Xunit;

namespace IdentityService.Tests.Fixtures;

/// <summary>
/// Segundo passo do login nos testes, pelas rotas de verdade: cadastra o segundo fator na primeira vez e usa o código
/// nas seguintes. Um passo TOTP não vale duas vezes: cabem três entradas por conta com o relógio parado e duas com o real.
/// </summary>
public static class SegundoFator
{
    private static readonly ConcurrentDictionary<string, (byte[] Secret, long LastStep)> Aparelhos = new();

    /// <summary>Chave só deste processo de teste; os processos filhos a herdam.</summary>
    [ModuleInitializer]
    internal static void DefinirChave() => Environment.SetEnvironmentVariable(
        AesGcmSecretProtector.KeyVariable, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));

    /// <summary>Login com senha e, se a API pedir, com o segundo fator. <paramref name="now"/>: o relógio do servidor de teste.</summary>
    public static async Task<HttpResponseMessage> EntrarAsync(HttpClient client, string email, string password, DateTimeOffset? now = null) =>
        await CompletarAsync(client, await client.PostAsJsonAsync("/api/v1/auth/login", new { email, password }), email, now);

    /// <summary>Devolve a resposta com a sessão. Recusa ou conta sem segundo fator: a própria resposta do login.</summary>
    public static async Task<HttpResponseMessage> CompletarAsync(HttpClient client, HttpResponseMessage login, string email, DateTimeOffset? now = null)
    {
        if (login.StatusCode != HttpStatusCode.OK)
            return login;
        var body = JsonSerializer.Deserialize<JsonElement>(await login.Content.ReadAsStringAsync());
        if (!body.TryGetProperty("mfa_required", out _))
            return login;

        Assert.False(body.TryGetProperty("access_token", out _));
        var token = body.GetProperty("mfa_token").GetString()!;
        var enroll = body.GetProperty("enroll").GetBoolean();
        if (enroll)
        {
            var created = await PostAsync(client, "enroll", new { mfa_token = token });
            Assert.Equal(HttpStatusCode.OK, created.StatusCode);
            var secret = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("secret_base32").GetString()!;
            Aparelhos[email] = (FromBase32(secret), 0);
        }

        var (key, last) = Aparelhos[email];
        var step = ProximoPasso(now ?? DateTimeOffset.UtcNow, stopped: now != null, last);
        Aparelhos[email] = (key, step);
        return await PostAsync(client, enroll ? "confirm" : "verify", new { mfa_token = token, code = Totp.Compute(key, step) });
    }

    /// <summary>
    /// Passo do próximo código. Com o relógio parado, começa no anterior ao atual, e cabem três. Com o real, começa no atual,
    /// que ainda serve se o passo virar antes de o servidor conferir, e cabem dois.
    /// </summary>
    public static long ProximoPasso(DateTimeOffset now, bool stopped, long lastStep) =>
        Math.Max(now.ToUnixTimeSeconds() / 30 - (stopped ? 1 : 0), lastStep + 1);

    /// <summary>Um IP por pedido, para o limite por IP não misturar testes; <paramref name="ip"/> fixa o endereço.</summary>
    public static Task<HttpResponseMessage> PostAsync(HttpClient client, string route, object body, string? ip = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/auth/mfa/{route}") { Content = JsonContent.Create(body) };
        request.Headers.Add("X-Forwarded-For", ip ?? NovoIp());
        return client.SendAsync(request);
    }

    /// <summary>
    /// Origem nova: 28 bits sorteados no prefixo /48 da faixa de documentação 3fff::/20. O Redis é o mesmo em toda a suíte, e
    /// os 16 bits de 2001:db8::/32 repetiriam origem entre testes.
    /// </summary>
    public static string NovoIp()
    {
        var random = RandomNumberGenerator.GetBytes(14);
        random[0] &= 0x0f;
        return new IPAddress([0x3f, 0xff, .. random]).ToString();
    }

    public static byte[] FromBase32(string text)
    {
        var bits = string.Concat(text.Select(c => Convert.ToString("ABCDEFGHIJKLMNOPQRSTUVWXYZ234567".IndexOf(c), 2).PadLeft(5, '0')));
        return Enumerable.Range(0, bits.Length / 8).Select(i => Convert.ToByte(bits.Substring(i * 8, 8), 2)).ToArray();
    }
}
