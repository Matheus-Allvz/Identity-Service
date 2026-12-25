using System.Text;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Config;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M00Transversal.Telemetry;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M02Refresh;
using IdentityService.Modules.M04Projetos;
using IdentityService.Modules.M05Acessos;
using IdentityService.Modules.M07Chaves;
using IdentityService.Modules.M08Acessos;
using IdentityService.Modules.M09Logout;
using IdentityService.Modules.M10EstadoUsuario;
using IdentityService.Modules.M11Esquema;
using IdentityService.Modules.M15Docs;
using Microsoft.EntityFrameworkCore;

// Subcomando da imagem (T-002): imprime o hash Argon2id da senha lida da entrada padrão e sai, sem subir o servidor.
if (args.Length > 0 && args[0] == IdentityService.Modules.M01Login.HashPasswordCommand.Name)
{
    Environment.Exit(IdentityService.Modules.M01Login.HashPasswordCommand.RunWithConsole());
    return;
}

// Subcomando da imagem (ADR-27 §2.6): zera o segundo fator, destrava a conta e revoga as sessões, sem subir o servidor.
if (args.Length > 0 && args[0] == IdentityService.Modules.M01Login.RecoverAccountCommand.Name)
{
    Environment.Exit(await IdentityService.Modules.M01Login.RecoverAccountCommand.RunAsync(
        args[1..], WebApplication.CreateBuilder().Configuration, Console.Out, Console.Error));
    return;
}

var builder = WebApplication.CreateBuilder(args);

// PRS-54: Decodificação Latin-1 para headers em Kestrel
builder.WebHost.ConfigureKestrel(options =>
{
    options.RequestHeaderEncodingSelector = _ => Encoding.Latin1;
    if (EnvironmentConfigResolver.TryGetListenPort(builder.Configuration, out var port))
    {
        options.ListenAnyIP(port);
    }
});

var isTesting = builder.Environment.IsEnvironment("Testing") || args.Contains("--testing");
string? dbConnectionString;
try
{
    dbConnectionString = EnvironmentConfigResolver.ResolveRuntimePostgresConnectionString(builder.Configuration);
}
catch (FormatException ex) when (!isTesting)
{
    // DB_SCHEMA, DATABASE_URL e afins: a mensagem cita só o nome da variável.
    StartupLog.Fatal(builder.Configuration, "IdentityService.Startup", ex.Message);
    Environment.Exit(1);
    return;
}

var redisConnectionString = EnvironmentConfigResolver.ResolveRedisConnectionString(builder.Configuration);

// D-25: Validação das variáveis de ambiente obrigatórias
if (!isTesting)
{
    if (string.IsNullOrWhiteSpace(dbConnectionString) ||
        string.IsNullOrWhiteSpace(redisConnectionString))
    {
        StartupLog.Fatal(builder.Configuration, "IdentityService.Startup", "Variáveis de ambiente obrigatórias não fornecidas (DB_CONNECTION_STRING/DB_HOST/DATABASE_URL, REDIS_CONNECTION_STRING/REDIS_HOST/REDIS_URL).");
        Environment.Exit(1);
        return;
    }
}

// Registro dos módulos
builder.Services.AddM00Transversal(builder.Configuration);
try
{
    builder.Services.AddM01Login(builder.Configuration);
}
catch (InvalidOperationException ex) when (!isTesting)
{
    // MFA_ENCRYPTION_KEY e prazos: a mensagem cita só o nome da variável. Em Testing a exceção sobe para o host de teste.
    StartupLog.Fatal(builder.Configuration, "IdentityService.Startup", ex.Message);
    Environment.Exit(1);
    return;
}

builder.Services.AddM02Refresh();
builder.Services.AddM07Chaves();
builder.Services.AddM08Acessos();
builder.Services.AddM09Logout();
builder.Services.AddM11Esquema(builder.Configuration);

// NEW-13 (ADR-18 §2.8): recuperação de senha por e-mail. Valor inválido encerra a subida citando só o nome da variável
// (nunca o valor; a chave do Resend nunca vai para log). Em Testing a exceção sobe para o host de teste.
IdentityService.Modules.M01Login.PasswordReset.PasswordResetSettings passwordReset;
try
{
    passwordReset = IdentityService.Modules.M01Login.PasswordReset.PasswordResetSettings.Resolve(builder.Configuration);
}
catch (InvalidOperationException ex) when (!isTesting)
{
    StartupLog.Fatal(builder.Configuration, "IdentityService.Startup", ex.Message);
    Environment.Exit(1);
    return;
}

// T-008: ligada, o cliente do Resend entra antes, para o TryAdd do AddM01PasswordReset não registrar o dublê inerte.
IdentityService.Modules.M01Login.PasswordReset.Mail.PasswordResetMailRegistration.AddM01PasswordResetMail(builder.Services, passwordReset);
builder.Services.AddM01PasswordReset(passwordReset);

var app = builder.Build();

if (passwordReset.Enabled && !passwordReset.MailConfigured)
{
    // Só os nomes das variáveis que faltam: o EP-24 seguirá respondendo 202 sem enviar.
    app.Logger.LogWarning("Recuperação de senha ligada sem configuração de e-mail ({Missing}): nenhum código será enviado.",
        string.Join(", ", passwordReset.MissingMailVariables));
}

// A-03: fora de Development e Testing, a chave de assinatura é validada na subida (PEM ilegível, não RSA ou
// menor que 2048 bits encerra o processo); antes o serviço subia e respondia 500 em todas as rotas.
if (!isTesting && !app.Environment.IsDevelopment())
{
    try
    {
        _ = app.Services.GetRequiredService<IdentityService.Modules.M00Transversal.Auth.ISigningKey>();
    }
    catch (Exception ex)
    {
        StartupLog.Fatal(builder.Configuration, "IdentityService.Startup", $"Chave de assinatura inválida: {ex.Message}");
        Environment.Exit(1);
        return;
    }
}

// Migrações no arranque quando connection string está disponível
var migrationsOk = false;
if (!string.IsNullOrWhiteSpace(dbConnectionString))
{
    try
    {
        await IdentityService.Modules.M11Esquema.SchemaMigrator.EnsureSchemaExistsAsync(
            dbConnectionString,
            string.IsNullOrWhiteSpace(builder.Configuration["DB_CONNECTION_STRING"]) ? builder.Configuration["DB_SCHEMA"] : null,
            app.Logger);
        var autoMigrate = IdentityService.Modules.M11Esquema.SchemaMigrator.ResolveAutoMigrate(builder.Configuration);
        await IdentityService.Modules.M11Esquema.ModuleRegistration.MigrateDatabaseAsync(dbConnectionString, autoMigrate, app.Logger);
        migrationsOk = true;
    }
    catch (Exception ex)
    {
        if (!isTesting)
        {
            StartupLog.Fatal(builder.Configuration, "IdentityService.Startup", $"Falha ao executar migrações: {ex.Message}");
            Environment.Exit(1);
            return;
        }
    }
}

// NEW-10 (T-004): cria o primeiro PLATFORM_ADMIN a partir das variáveis PLATFORM_ADMIN_BOOTSTRAP_*, depois das migrações
// e antes de aceitar tráfego. Sem as variáveis, não toca no banco.
// Só roda se as migrações terminaram bem (com migração pendente e AUTO_MIGRATE=false a subida já falhou antes).
if (migrationsOk && !string.IsNullOrWhiteSpace(dbConnectionString))
{
    // T-005: fora de Development e Testing, configuração inválida ou erro de banco na criação encerram a subida.
    var strictBootstrap = !isTesting && !app.Environment.IsDevelopment();
    try
    {
        var bootstrap = await IdentityService.Modules.M01Login.PlatformAdminBootstrapper.RunAsync(app.Services, app.Configuration, app.Logger);
        if (bootstrap.Outcome == IdentityService.Modules.M01Login.PlatformAdminBootstrapOutcome.Invalid)
        {
            if (strictBootstrap)
            {
                StartupLog.Fatal(builder.Configuration, "IdentityService.Startup", $"Primeiro admin da plataforma inválido: {bootstrap.Detail}");
                Environment.Exit(1);
                return;
            }

            app.Logger.LogWarning("Primeiro admin da plataforma não será criado: {Detail}.", bootstrap.Detail);
        }
    }
    catch (Exception ex)
    {
        if (strictBootstrap)
        {
            // Só o tipo do erro: a mensagem do banco pode trazer valores.
            StartupLog.Fatal(builder.Configuration, "IdentityService.Startup",
                $"Falha ao criar o primeiro admin da plataforma ({ex.GetType().Name}); nenhuma conta parcial foi gravada.");
            Environment.Exit(1);
            return;
        }

        throw;
    }
}

// Pipeline transversal
app.UseM00Transversal();

// Endpoints dos módulos
app.MapM01Login();
app.MapM02Refresh();
app.MapM04Projetos();
app.MapM05Acessos();
app.MapM07Chaves();
app.MapM08Acessos();
app.MapM09Logout();
app.MapM10EstadoUsuario();
app.MapM15Docs(app.Configuration);
app.MapM00Auditoria();
app.MapM00Metrics();

// Probes de Saúde
app.MapGet("/health", () => Results.Ok(new { status = "UP" }));
app.MapGet("/health/live", () => Results.Ok(new { status = "UP" }));

// Causa raiz só no log: a rota é anônima. O EF embrulha a falha de conexão numa mensagem genérica.
void LogDown(string check, Exception ex) =>
    app.Logger.LogWarning("Prontidão: {Check} indisponível ({Error}): {Detail}", check, ex.GetBaseException().GetType().Name, ex.GetBaseException().Message);

app.MapGet("/health/ready", async (IdentityService.Modules.M11Esquema.Persistence.IdentityDbContext dbContext, IServiceProvider sp, CancellationToken ct) =>
{
    var checks = new Dictionary<string, string>();
    bool healthy = true;

    try
    {
        // CanConnectAsync engoliria o motivo da falha.
        await dbContext.Database.ExecuteSqlRawAsync("SELECT 1", ct);
        checks["database"] = "UP";
    }
    catch (Exception ex)
    {
        LogDown("database", ex);
        checks["database"] = "DOWN";
        healthy = false;
    }

    var redis = sp.GetService<StackExchange.Redis.IConnectionMultiplexer>();
    if (redis != null)
    {
        try
        {
            await redis.GetDatabase().PingAsync();
            checks["redis"] = "UP";
        }
        catch (Exception ex)
        {
            LogDown("redis", ex);
            checks["redis"] = "DOWN";
            healthy = false;
        }
    }
    else
    {
        checks["redis"] = "UP (NOT_CONFIGURED)";
    }

    var result = new
    {
        status = healthy ? "UP" : "DOWN",
        checks
    };

    return healthy ? Results.Ok(result) : Results.Json(result, statusCode: 503);
});

app.Run();

public partial class Program;
