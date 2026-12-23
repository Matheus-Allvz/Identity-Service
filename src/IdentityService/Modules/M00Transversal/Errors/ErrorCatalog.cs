namespace IdentityService.Modules.M00Transversal.Errors;

public static class ErrorCatalog
{
    private static readonly Dictionary<string, (int Status, string Title)> Catalog = new()
    {
        ["ERR-VAL-001"] = (400, "Pedido inválido ou malformado"),
        ["ERR-VAL-003"] = (422, "Formato de e-mail ou política de palavra-passe violada"),
        ["ERR-REQ-001"] = (404, "Rota inexistente"),
        ["ERR-REQ-002"] = (405, "Método não permitido"),
        ["ERR-REQ-003"] = (413, "Corpo do pedido demasiado grande"),
        ["ERR-REQ-004"] = (415, "Tipo de conteúdo não suportado"),
        ["ERR-REQ-005"] = (429, "Limite de pedidos excedido"),
        ["ERR-AUTH-001"] = (401, "Credenciais inválidas"),
        ["ERR-AUTH-002"] = (401, "Token de acesso ausente, inválido, expirado ou revogado"),
        ["ERR-AUTH-004"] = (403, "Utilizador suspenso ou revogado globalmente"),
        ["ERR-AUTH-005"] = (401, "Refresh token inválido, revogado ou expirado"),
        ["ERR-AUTH-006"] = (401, "Reuso de refresh token detetado e sessão revogada"),
        ["ERR-AUTH-011"] = (403, "Troca de palavra-passe obrigatória"),
        ["ERR-AUTH-012"] = (401, "Segundo fator inválido ou expirado"),
        ["ERR-CTX-005"] = (409, "Conflito de unicidade de registo"),
        ["ERR-CTX-007"] = (403, "Permissão insuficiente"),
        ["ERR-CTX-008"] = (404, "Recurso de domínio não encontrado"),
        ["ERR-CTX-009"] = (409, "Operação recusada por regra de proteção da conta"),
        ["ERR-SYS-001"] = (500, "Erro interno do servidor"),
        ["ERR-SYS-002"] = (503, "Dependência indisponível"),
    };

    public static (int Status, string Title) GetInfo(string code)
    {
        if (Catalog.TryGetValue(code, out var info))
        {
            return info;
        }

        return (500, "Erro interno do servidor");
    }
}
