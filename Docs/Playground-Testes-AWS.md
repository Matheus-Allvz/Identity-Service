# Playground de testes: como testar o Identity na AWS

Página: `pages/index.html` (cartão C-071, feature 006), publicada em `pages-identity.matheus-alves.dev`. O ambiente padrão é **AWS (integração)**; **VPS (dados reais)** avisa que as escritas alteram dados reais. Nenhuma credencial no código: você digita e-mail e senha em **Credenciais**.

## 1. Abrir a página
Use o endereço publicado da página (HTTPS). Abrir o arquivo local envia origem nula e o CORS pode bloquear; a página avisa.

## 2. Certificado autoassinado (só quando a página NÃO está no domínio publicado)
No domínio publicado o repasse dispensa este passo.
O balanceador usa certificado autoassinado e o endereço é provisório. Se aparecer o aviso amarelo "Certificado do ambiente não aceito":
1. Clique em **Abrir o ambiente em outra aba**.
2. Escolha "Avançado" e "Continuar mesmo assim".
3. Volte e clique em **Já aceitei, testar de novo**.
Aceitar vale só para o seu navegador.

## 3. CORS e o repasse /aws-api
O serviço **não** implementa CORS e o gateway da AWS também não devolve. Para a página funcionar no navegador sem CORS, o Caddy da VPS, no site `pages-identity.matheus-alves.dev`, repassa `/aws-api/*` para o balanceador da AWS (`handle_path` + `reverse_proxy`, com o `Host` do balanceador e `tls_insecure_skip_verify`, porque o certificado dele é autoassinado). Na página publicada, o ambiente **AWS (integração)** usa a base `https://pages-identity.matheus-alves.dev/aws-api`: mesma origem, **sem CORS e sem aviso de certificado**. Fora desse domínio (por exemplo `localhost`), a página usa a URL direta do balanceador e volta a precisar do aceite do certificado e de CORS.

**Limites por IP compartilhados:** a AWS enxerga o IP da VPS, não o de quem testa. Os limites por IP (login e outros) passam a ser compartilhados entre todos os testadores; muitos erros seguidos de uma pessoa podem limitar as outras.

## 4. Fluxo guiado
Em **Fluxo feliz guiado**, execute na ordem: JWKS, login pré-contexto, ativar contexto, `/me`, trocar de contexto, refresh e logout (confere que o token anterior deixou de valer). Cada etapa mostra status, `correlation_id` e o curl (token e senha mascarados).
**Primeiro acesso:** se o login responder `403 ERR-AUTH-011`, abre o formulário de troca de senha (senha atual + nova, com as regras). Nada é guardado; depois da troca o login é refeito.

## 5. Opções de teste
- **Erros esperados:** senha errada, sem token, escopo errado (envia corpo vazio a uma rota só da plataforma: nada é criado) e token revogado. O resultado sai marcado como esperado ou inesperado. A "Força bruta (5x)" pede confirmação e pode bloquear a conta.
- **Ações do administrador:** abrem no console com os ids já preenchidos (grupo, empresa, usuário). A senha temporária aparece só na resposta; a página não a guarda.
- **Recuperação de senha:** interruptor desligado por padrão (EP-24 e EP-25). Se a rota responder 404 ou 405, a página diz que ainda não está publicada.

## 6. Testes automatizados
`node --test pages/tests/playground.test.mjs` (lógica pura) e a suíte .NET não muda (o serviço não foi alterado).
