using IdentityService.Modules.M01Login;
using IdentityService.Modules.M01Login.Interface;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IdentityService.Tests;

/// <summary>NEW-08: gerador de senha temporária e TTL (T-004). Os testes de troca de senha entram nas tarefas seguintes.</summary>
[Trait("Fase", "NEW08")]
public class M01TrocaSenhaTests
{
    private static IConfiguration Config(string? ttl)
    {
        var values = new Dictionary<string, string?>();
        if (ttl != null)
        {
            values[TemporaryPasswordTtl.VariableName] = ttl;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    [Fact]
    public void NEW08_GeradorSenhaTemporaria_CumprePoliticaEVaria()
    {
        var generator = new TemporaryPasswordGenerator([new RandomTemporaryPasswordStrategy()]);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < 1000; i++)
        {
            var p = generator.Generate("TEMPORARY_PASSWORD");

            Assert.Equal(20, p.Length);
            Assert.InRange(p.Length, 12, 128);
            Assert.Contains(p, char.IsUpper);
            Assert.Contains(p, char.IsLower);
            Assert.Contains(p, char.IsDigit);
            Assert.Contains(p, c => !char.IsLetterOrDigit(c));
            Assert.DoesNotContain(p, c => "\"'\\ 0O1lI".Contains(c));
            Assert.True(seen.Add(p), "senha repetida");
        }

        Assert.Throws<ArgumentException>(() => generator.Generate("EMAIL_INVITE"));
        Assert.Throws<ArgumentException>(() => generator.Generate(null!));
    }

    [Fact]
    public void NEW08_TtlSenhaTemporaria_PadraoOverrideEValorInvalido()
    {
        Assert.Equal(TimeSpan.FromHours(72), TemporaryPasswordTtl.Resolve(Config(null)).Value);
        Assert.Equal(TimeSpan.FromHours(24), TemporaryPasswordTtl.Resolve(Config("24")).Value);
        Assert.Equal(TimeSpan.FromHours(1), TemporaryPasswordTtl.Resolve(Config("1")).Value);
        Assert.Equal(TimeSpan.FromHours(168), TemporaryPasswordTtl.Resolve(Config("168")).Value);

        // Inválido: a aplicação não sobe (o registro do módulo falha já na configuração).
        foreach (var bad in new[] { "0", "169", "abc", "", " ", "-5", "2.5", "24h" })
        {
            Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddM01Login(Config(bad)));
        }

        // O valor configurado chega ao serviço registrado.
        var services = new ServiceCollection();
        services.AddSingleton(Config("24"));
        services.AddM01Login();
        using var provider = services.BuildServiceProvider();
        Assert.Equal(TimeSpan.FromHours(24), provider.GetRequiredService<TemporaryPasswordTtl>().Value);
    }
}
