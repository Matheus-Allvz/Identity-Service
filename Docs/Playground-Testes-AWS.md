# Playground de testes: como testar o Identity na AWS

Página: `pages/index.html` (cartão C-071, feature 006), publicada em `pages-identity.matheus-alves.dev` (publicação pendente). O ambiente padrão é **AWS (integração)**; **VPS (dados reais)** avisa que as escritas alteram dados reais. Nenhuma credencial no código: você digita e-mail e senha em **Credenciais**.

## 1. Abrir a página
Use o endereço publicado da página (HTTPS). Abrir o arquivo local envia origem nula e o CORS pode bloquear; a página avisa.

## 2. Certificado autoassinado (ambiente AWS Integração)
O balanceador usa certificado autoassinado e o endereço é provisório. Se aparecer o aviso amarelo "Certificado do ambiente não aceito":
1. Clique em **Abrir o ambiente em outra aba**.
2. Escolha "Avançado" e "Continuar mesmo assim".
3. Volte e clique em **Já aceitei, testar de novo**.
Aceitar vale só para o seu navegador.

## 3. CORS
O serviço **não** implementa CORS (decisão da pessoa). Quem responde ao `OPTIONS` é o gateway. Em 2026-12-08 o gateway da AWS ainda não devolve CORS (`OPTIONS /api/v1/auth/login` com `Origin: https://pages-identity.matheus-alves.dev` responde 405, sem `Access-Control-*`), então a página só funciona a partir desse domínio depois que a infra liberar. Pedido à infra: responder 204 ao `OPTIONS` e devolver nas respostas reais `Access-Control-Allow-Origin` com a origem da página, `Allow-Headers: Authorization, Content-Type, X-Correlation-Id`, `Allow-Methods: GET, POST, PUT, PATCH, DELETE, OPTIONS` e `Expose-Headers: X-Correlation-Id, Retry-After`. Se o aviso for "CORS bloqueado", a página mostra a origem e a base chamada para enviar à infra.

## 4. Fluxo guiado
Em **Fluxo feliz guiado**, execute na ordem: JWKS, login pré-contexto, ativar contexto, `/me`, trocar de contexto, refresh e logout (confere que o token anterior deixou de valer). Cada etapa mostra status, `correlation_id` e o curl (token e senha mascarados).
**Primeiro acesso:** se o login responder `403 ERR-AUTH-011`, abre o formulário de troca de senha (senha atual + nova, com as regras). Nada é guardado; depois da troca o login é refeito.

## 5. Opções de teste
- **Erros esperados:** senha errada, sem token, escopo errado (envia corpo vazio a uma rota só da plataforma: nada é criado) e token revogado. O resultado sai marcado como esperado ou inesperado. A "Força bruta (5x)" pede confirmação e pode bloquear a conta.
- **Ações do administrador:** abrem no console com os ids já preenchidos (grupo, empresa, usuário). A senha temporária aparece só na resposta; a página não a guarda.
- **Recuperação de senha:** interruptor desligado por padrão (EP-24 e EP-25). Se a rota responder 404 ou 405, a página diz que ainda não está publicada.

## 6. Testes automatizados
`node --test pages/tests/playground.test.mjs` (lógica pura) e a suíte .NET não muda (o serviço não foi alterado).
