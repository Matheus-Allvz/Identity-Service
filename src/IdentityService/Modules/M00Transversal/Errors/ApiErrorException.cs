namespace IdentityService.Modules.M00Transversal.Errors;

public class ApiErrorException : Exception
{
    public string Code { get; }

    /// <summary>
    /// O campo do corpo que falhou, no <c>ERR-VAL-001</c> (ADR-27 §2.4). Sempre um nome que a rota conhece: a chave
    /// desconhecida é texto de quem chama, e a resposta não a repete.
    /// </summary>
    public string? Field { get; }

    public ApiErrorException(string code) : base(code)
    {
        Code = code;
    }

    public ApiErrorException(string code, string message, string? field = null) : base(message)
    {
        Code = code;
        Field = field;
    }
}
