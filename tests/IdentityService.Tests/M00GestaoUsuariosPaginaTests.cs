using System.Text.Json;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M00Transversal.Paging;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Npgsql;
using Xunit;

namespace IdentityService.Tests;

/// <summary>
/// Gestão de usuários, T-010 (C5, ADR-23): página comum (<c>page</c>, <c>page_size</c>, formato da resposta e
/// <c>total_pages</c>) e escape de <c>%</c>, <c>_</c> e <c>\</c> no termo de busca.
/// </summary>
[Trait("Fase", "GestaoUsuarios")]
public class M00GestaoUsuariosPaginaTests
{
    private static IQueryCollection Query(params (string Key, string[] Values)[] pairs) =>
        new QueryCollection(pairs.ToDictionary(p => p.Key, p => new StringValues(p.Values)));

    [Fact]
    public void AC_001_2_SemParametros_UsaPadroes()
    {
        var request = PageRequest.FromQuery(Query());
        Assert.Equal(1, request.Page);
        Assert.Equal(20, request.PageSize);
        Assert.Equal(0, request.Offset);
    }

    [Theory]
    [InlineData("1", "1", 0)]
    [InlineData("3", "100", 200)]
    [InlineData("2", "20", 20)]
    [InlineData("2147483647", "100", 214748364600)]
    public void AC_001_2_LimitesValidos_SaoAceitos(string page, string pageSize, long offset)
    {
        var request = PageRequest.FromQuery(Query(("page", [page]), ("page_size", [pageSize])));
        Assert.Equal(int.Parse(page), request.Page);
        Assert.Equal(int.Parse(pageSize), request.PageSize);
        Assert.Equal(offset, request.Offset);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("+1")]
    [InlineData("1.0")]
    [InlineData("1,0")]
    [InlineData(" 1")]
    [InlineData("1e1")]
    [InlineData("abc")]
    [InlineData("")]
    [InlineData("2147483648")]
    public void AC_001_2_PageInvalido_Da400ErrVal001(string page)
    {
        var ex = Assert.Throws<ApiErrorException>(() => PageRequest.FromQuery(Query(("page", [page]))));
        Assert.Equal("ERR-VAL-001", ex.Code);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("101")]
    [InlineData("-5")]
    [InlineData("20.5")]
    [InlineData("x")]
    [InlineData("")]
    public void AC_001_2_PageSizeInvalido_Da400ErrVal001(string pageSize)
    {
        var ex = Assert.Throws<ApiErrorException>(() => PageRequest.FromQuery(Query(("page_size", [pageSize]))));
        Assert.Equal("ERR-VAL-001", ex.Code);
    }

    [Fact]
    public void AC_001_2_ParametroRepetido_Da400ErrVal001()
    {
        Assert.Equal("ERR-VAL-001",
            Assert.Throws<ApiErrorException>(() => PageRequest.FromQuery(Query(("page", ["1", "2"])))).Code);
        Assert.Equal("ERR-VAL-001",
            Assert.Throws<ApiErrorException>(() => PageRequest.FromQuery(Query(("page_size", ["10", "10"])))).Code);
    }

    [Theory]
    [InlineData(0, 20, 0)]
    [InlineData(1, 20, 1)]
    [InlineData(20, 20, 1)]
    [InlineData(21, 20, 2)]
    [InlineData(100, 100, 1)]
    [InlineData(101, 100, 2)]
    [InlineData(5, 1, 5)]
    public void AC_001_5_TotalPages_EhTetoEZeroQuandoVazio(long totalItems, int pageSize, long expected)
    {
        Assert.Equal(expected, PagedResult<int>.TotalPagesFor(totalItems, pageSize));
    }

    [Fact]
    public void AC_001_5_Vazio_TemTotalPagesZero()
    {
        var result = PagedResult<string>.Create([], new PageRequest(1, 20), 0);
        Assert.Empty(result.Items);
        Assert.Equal(0, result.TotalItems);
        Assert.Equal(0, result.TotalPages);
    }

    [Fact]
    public void AC_001_2_PaginaAlemDoFim_EhVaziaComTotaisCorretos()
    {
        var result = PagedResult<string>.Create([], new PageRequest(9, 20), 41);
        Assert.Empty(result.Items);
        Assert.Equal(9, result.Page);
        Assert.Equal(41, result.TotalItems);
        Assert.Equal(3, result.TotalPages);
    }

    [Fact]
    public void ADR_23_Resposta_SerializaNoFormatoComum()
    {
        var json = JsonSerializer.Serialize(PagedResult<string>.Create(["a", "b"], new PageRequest(2, 2), 5));
        Assert.Equal("{\"items\":[\"a\",\"b\"],\"page\":2,\"page_size\":2,\"total_items\":5,\"total_pages\":3}", json);
    }

    [Theory]
    [InlineData("ana", "ana")]
    [InlineData("100%", "100\\%")]
    [InlineData("a_b", "a\\_b")]
    [InlineData("c:\\dir", "c:\\\\dir")]
    [InlineData("%_\\", "\\%\\_\\\\")]
    [InlineData("\\%", "\\\\\\%")]
    [InlineData("", "")]
    public void ADR_23_EscapeLike_TornaCuringasLiterais(string term, string expected)
    {
        Assert.Equal(expected, SearchTerm.EscapeLike(term));
        Assert.Equal("%" + expected + "%", SearchTerm.ContainsPattern(term));
    }
}

/// <summary>T-010: o padrão escapado, no <c>ILIKE</c> do PostgreSQL, casa só o texto literal.</summary>
[Trait("Fase", "GestaoUsuarios")]
[Collection("SharedContainers")]
public class M00GestaoUsuariosPaginaBancoTests
{
    private readonly TestcontainersFixture _fixture;

    public M00GestaoUsuariosPaginaBancoTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    [Theory(Timeout = 60000)]
    [InlineData("100%", "Desconto 100% garantido", true)]
    [InlineData("100%", "Desconto 1000 garantido", false)]
    [InlineData("a_b", "x A_B y", true)]
    [InlineData("a_b", "axb", false)]
    [InlineData("c:\\d", "C:\\D", true)]
    [InlineData("c:\\d", "c:d", false)]
    [InlineData("%", "sem curinga", false)]
    [InlineData("_", "sem curinga", false)]
    [InlineData("ANA", "Mariana", true)]
    public async Task ADR_23_PadraoEscapado_NoILike_CasaSoOLiteral(string term, string text, bool expected)
    {
        await using var conn = new NpgsqlConnection(_fixture.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT @text ILIKE @pattern", conn);
        cmd.Parameters.AddWithValue("text", text);
        cmd.Parameters.AddWithValue("pattern", SearchTerm.ContainsPattern(term));
        Assert.Equal(expected, (bool)(await cmd.ExecuteScalarAsync())!);
    }
}
