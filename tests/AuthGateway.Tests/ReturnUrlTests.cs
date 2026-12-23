using Xunit;

namespace AuthGateway.Tests;

public class ReturnUrlTests
{
    private static readonly ProjectView[] Projetos =
    [
        new("projeto", "Projeto", new Uri("https://projeto.com"), "", "USER"),
        new("outro", "Outro", new Uri("https://outro.com:8443/inicio"), "", "USER")
    ];

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/x")]
    [InlineData("projeto.com")]
    [InlineData("//mal.com")]
    [InlineData("//projeto.com/x")]
    [InlineData("http://projeto.com/x")]
    [InlineData("http://projeto.com:443/x")]
    [InlineData("https://mal.com")]
    [InlineData("https://projeto.com.mal.com")]
    [InlineData("https://sub.projeto.com")]
    [InlineData("https://projeto.com@mal.com")]
    [InlineData("https://mal.com@projeto.com")]
    [InlineData("https://mal.com\\@projeto.com")]
    [InlineData("https://mal.com/https://projeto.com")]
    [InlineData("https://projeto.com:8443/x")]
    [InlineData("https://outro.com/x")]
    [InlineData("javascript:alert(1)//projeto.com")]
    [InlineData("data:text/html,projeto.com")]
    public void Endereco_que_nao_e_de_um_projeto_e_recusado(string? raw) => Assert.Null(ReturnUrl.Resolve(raw, Projetos, "com"));

    [Theory]
    [InlineData("https://projeto.com/x?a=1&b=2")]
    [InlineData("https://projeto.com/x?q=caf%C3%A9%20%26&z=#parte")]
    [InlineData("https://outro.com:8443/y")]
    public void Endereco_de_um_projeto_volta_inteiro(string raw) => Assert.Equal(raw, ReturnUrl.Resolve(raw, Projetos, "com")?.AbsoluteUri);

    [Theory]
    [InlineData("projeto.com", true)]
    [InlineData("PROJETO.com", true)]
    [InlineData("outro.com", false)]
    [InlineData("jeto.com", false)]
    [InlineData("sub.projeto.com", false)]
    public void So_volta_para_dentro_do_dominio_do_cookie(string dominio, bool volta) =>
        Assert.Equal(volta, ReturnUrl.Resolve("https://projeto.com/x", Projetos, dominio) != null);

    [Fact]
    public void Sem_projeto_nada_e_seguido() => Assert.Null(ReturnUrl.Resolve("https://projeto.com/x", [], "com"));
}
