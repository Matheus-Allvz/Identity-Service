using System.Threading.RateLimiting;
using AuthGateway.Verificacao;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc.RazorPages;
using StackExchange.Redis;

namespace AuthGateway;

/// <summary>Dentro do namespace, e não solta como a do Identity: os testes referenciam os dois projetos.</summary>
public class Program
{
    public static async Task<int> Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        GatewaySettings settings;
        try
        {
            settings = GatewaySettings.Load(builder.Configuration);
        }
        catch (InvalidOperationException ex)
        {
            await Console.Error.WriteLineAsync(ex.Message);
            return 1;
        }

        // Os registros informativos do ASP.NET citam o endereço inteiro do pedido, com o voltar.
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        // Folga para e-mail, senha e o token do formulário, e menos que o limite do Identity mesmo depois de virar JSON.
        builder.WebHost.ConfigureKestrel(o => (o.AddServerHeader, o.Limits.MaxRequestBodySize, o.Limits.MaxRequestLineSize) = (false, 8 * 1024, VerifyEndpoint.MaxRequestLine));

        var redis = await ConnectionMultiplexer.ConnectAsync(settings.Redis);
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<IConnectionMultiplexer>(redis);
        builder.Services.AddSingleton<IGatewaySessions, GatewaySessions>();
        builder.Services.AddSingleton<SessionVerifier>();
        builder.Services.AddHttpClient<IIdentityClient, IdentityClient>(c =>
                (c.BaseAddress, c.Timeout, c.MaxResponseContentBufferSize) = (settings.IdentityUrl, Timeout.InfiniteTimeSpan, 1024 * 1024))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false })
            .RemoveAllLoggers(); // quatro linhas por chamada; o que interessa o IdentityClient registra
        // Nome fixo: por padrão ele sai da pasta do serviço, e mudá-la invalidaria os formulários abertos.
        builder.Services.AddDataProtection().SetApplicationName("auth-gateway").PersistKeysToStackExchangeRedis(redis, "gw:dataprotection");
        builder.Services.AddAntiforgery(o =>
        {
            // __Host-: só este endereço grava o cookie; outro subdomínio não consegue plantar um.
            o.Cookie.Name = "__Host-ma_formulario";
            o.Cookie.Path = "/";
            o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            o.Cookie.SameSite = SameSiteMode.Lax;
        });
        builder.Services.AddRateLimiter(LimitLogins);
        builder.Services.AddRazorPages();

        var app = builder.Build();
        app.Use((context, next) =>
        {
            // O Caddy fala HTTP com o gateway, mas o endereço público é sempre https, sem depender de cabeçalho.
            context.Request.Scheme = Uri.UriSchemeHttps;
            // O que o /verificar mostra sai no domínio do projeto, onde 'self' seria ele.
            var self = VerifyEndpoint.Matches(context.Request.Path) ? settings.PublicOrigin : "'self'";
            context.Response.OnStarting(() =>
            {
                var headers = context.Response.Headers;
                // form-action vale também para o redirecionamento depois do envio: sem os subdomínios, a volta ao projeto trava.
                headers.ContentSecurityPolicy = $"default-src 'none'; style-src {self}; img-src {self}; "
                    + $"form-action {self} https://{settings.CookieDomain} https://*.{settings.CookieDomain}; frame-ancestors 'none'; base-uri 'none'";
                // no-referrer faria o navegador mandar Origin: null nos envios.
                headers["Referrer-Policy"] = "same-origin";
                headers.XContentTypeOptions = "nosniff";
                if (headers.CacheControl.Count == 0)
                {
                    headers.CacheControl = "no-store";
                }

                return Task.CompletedTask;
            });
            return next(context);
        });
        app.UseExceptionHandler(new ExceptionHandlerOptions
        {
            ExceptionHandlingPath = "/aviso",
            StatusCodeSelector = StatusFor,
            // Redis fora se repete a cada acesso: uma linha, sem a pilha, com o motivo que ele der (sem memória, só leitura).
            SuppressDiagnosticsCallback = c =>
            {
                var redisDown = StatusFor(c.Exception) == StatusCodes.Status503ServiceUnavailable;
                if (redisDown)
                {
                    app.Logger.LogError("Redis fora: {Reason}.", c.Exception is RedisServerException refused ? refused.Message : c.Exception.GetType().Name);
                }

                return redisDown;
            }
        });
        app.UseStatusCodePagesWithReExecute("/aviso");
        app.UseMiddleware<RequestGuard>();
        app.UseStaticFiles(new StaticFileOptions
        {
            // O endereço leva a versão do arquivo (asp-append-version).
            OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable"
        });
        app.UseRouting();
        app.UseRateLimiter();

        // Pronto é o Redis responder; o Identity fora não derruba o gateway (ADR-27 §2.9).
        app.MapGet("/health", async () =>
        {
            try
            {
                await redis.GetDatabase().PingAsync();
                return Results.Ok(new { status = "UP" });
            }
            catch (Exception ex) when (ex is RedisException or TimeoutException)
            {
                return Results.Json(new { status = "DOWN" }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });
        app.MapPost("/sair", LogoutAsync);
        app.Map(VerifyEndpoint.Path, VerifyEndpoint.HandleAsync);
        app.MapRazorPages();

        await app.RunAsync();
        return 0;
    }

    private static async Task<IResult> LogoutAsync(HttpContext context, IAntiforgery antiforgery, GatewaySettings settings,
        IGatewaySessions sessions, IIdentityClient identity, TimeProvider time, ILogger<Program> logger)
    {
        if (!await antiforgery.IsRequestValidAsync(context))
        {
            return Results.StatusCode(StatusCodes.Status400BadRequest);
        }

        if (SessionCookie.Read(context.Request) is { } cookie)
        {
            // Com o Redis fora, para aqui com 503 e o cookie fica: sem ele, ninguém mais conseguiria encerrar a sessão.
            var session = await sessions.GetAsync(cookie, CancellationToken.None);
            await sessions.DeleteAsync(cookie, CancellationToken.None);
            SessionCookie.Delete(context.Response, settings);
            if (session != null)
            {
                await identity.EndSessionAsync(new(session.AccessToken, session.AccessExpiresAt, session.RefreshToken), session.UserId,
                    context.Connection.RemoteIpAddress!, time, logger);
            }
        }

        return Results.Redirect("/entrar");
    }

    /// <summary>
    /// Envios de login por minuto: 20 por origem e 300 no total. A origem vem antes, para o que ela já teve recusado não
    /// gastar o total dos outros.
    /// </summary>
    private static void LimitLogins(Microsoft.AspNetCore.RateLimiting.RateLimiterOptions options)
    {
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        options.GlobalLimiter = PartitionedRateLimiter.CreateChained(
            PerMinute(20, context => RequestGuard.Origin(context.Connection.RemoteIpAddress!)),
            PerMinute(300, _ => "total"));

        // ponytail: contagem em memória, porque há uma instância só; com mais de uma, contar no Redis.
        static PartitionedRateLimiter<HttpContext> PerMinute(int limit, Func<HttpContext, string> key) =>
            PartitionedRateLimiter.Create<HttpContext, string>(context => IsLogin(context)
                ? RateLimitPartition.GetFixedWindowLimiter(key(context), _ => new() { PermitLimit = limit, Window = TimeSpan.FromMinutes(1) })
                : RateLimitPartition.GetNoLimiter(""));

        // Pela página que a rota achou, e não pelo texto do endereço, que tem mais de uma grafia.
        static bool IsLogin(HttpContext context) => HttpMethods.IsPost(context.Request.Method)
            && context.GetEndpoint()?.Metadata.GetMetadata<PageActionDescriptor>()?.ViewEnginePath == "/Entrar";
    }

    /// <summary>Redis fora é 503; corpo grande ou malformado, o status do Kestrel. O motivo pode vir embrulhado.</summary>
    private static int StatusFor(Exception exception)
    {
        for (var ex = exception; ex != null; ex = ex.InnerException)
        {
            switch (ex)
            {
                case RedisException or RedisTimeoutException:
                    return StatusCodes.Status503ServiceUnavailable;
                case BadHttpRequestException bad:
                    return bad.StatusCode;
                case InvalidDataException:
                    return StatusCodes.Status400BadRequest;
            }
        }

        return StatusCodes.Status500InternalServerError;
    }
}
