<#
.SYNOPSIS
  Monta o pacote zip de entrega da equipe de Autenticação (Identity-Service).

.DESCRIPTION
  Gera o zip FORA do Git, numa pasta "Entrega" ao lado do repositório. O conteúdo vem do
  git archive da referência informada (só o que é versionado) e do planejamento local
  (PRDs, RFCs, TDDs e ADRs), sem arquivos internos da equipe.

  Estrutura do zip:
    LEIA-ME.md                              por onde começar
    Relatorio-Tecnico-Autenticacao.md       relatório técnico
    Manual-Implementacao-Autenticacao.md    manual de implementação
    fontes/                                 o projeto (o manual roda a partir daqui)
    documentacao/                           Docs/, Etapa1/, Etapa2/ e specs/
    planejamento/                           PRDs, RFCs, TDDs e ADRs (001 a 007 e adrs/)

  Depois de gerar, confere que nada proibido entrou e roda a varredura de segredos
  (os mesmos padrões do .github/workflows/secret-scan.yml e do .githooks/pre-commit).

.PARAMETER Ref
  Referência do Git usada no git archive (padrão: HEAD).

.PARAMETER Saida
  Pasta onde o zip é gravado (padrão: ../Entrega, ao lado do repositório).

.PARAMETER Planejamento
  Pasta com o planejamento (subpastas 001-*, 002-*, ... e adrs/). Padrão: a pasta de
  especificação local do repositório principal, que não é versionada.

.EXAMPLE
  pwsh scripts/montar-entrega.ps1
#>
[CmdletBinding()]
param(
    [string]$Ref = 'HEAD',
    [string]$Saida,
    [string]$Planejamento
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Invoke-Git {
    $out = & git @args
    if ($LASTEXITCODE -ne 0) { throw "git $($args -join ' ') falhou ($LASTEXITCODE)" }
    $out
}

$repo = (Invoke-Git rev-parse --show-toplevel).Trim()
# Repositório principal (o worktree original), onde fica o planejamento local.
$commonDir = (Invoke-Git -C $repo rev-parse --path-format=absolute --git-common-dir).Trim()
$repoPrincipal = Split-Path $commonDir -Parent

if (-not $Saida) { $Saida = Join-Path (Split-Path $repo -Parent) 'Entrega' }
if (-not $Planejamento) { $Planejamento = Join-Path (Join-Path $repoPrincipal ('.' + 'aracne')) 'spec' }
if (-not (Test-Path $Planejamento -PathType Container)) { throw "Pasta de planejamento não encontrada: $Planejamento" }

$commit = (Invoke-Git -C $repo rev-parse --short $Ref).Trim()
$data = Get-Date -Format 'yyyy-MM-dd'
$nome = "Entrega-Autenticacao-Identity-Service-$data"
$tmp = Join-Path ([IO.Path]::GetTempPath()) "$nome-$([guid]::NewGuid().ToString('N').Substring(0,8))"
$raiz = Join-Path $tmp $nome
New-Item -ItemType Directory -Force $raiz | Out-Null

function Export-Arquivo([string]$destino, [string[]]$caminhos) {
    New-Item -ItemType Directory -Force $destino | Out-Null
    # zip em vez de tar: o tar disponível muda conforme o shell (GNU tar não aceita C:\).
    $parte = Join-Path $tmp 'parte.zip'
    Invoke-Git -C $repo archive --format=zip -o $parte $Ref -- @caminhos | Out-Null
    [IO.Compression.ZipFile]::ExtractToDirectory($parte, $destino)
    Remove-Item $parte
}

Write-Host "Referência: $Ref ($commit)"

# 1. fontes/: o projeto, só o que é versionado. Docs/sdks e as coleções do Postman entram
#    porque o manual as usa a partir da raiz do projeto.
$fontes = @(
    'src', 'tests', 'pages', 'Dockerfile', '.dockerignore', '.gitignore', '.config',
    'docker-compose.yml', 'docker-compose.infra.yml', '.env.example', 'global.json',
    'IdentityService.slnx', 'Directory.Build.props', 'deploy.sh', '.github/workflows',
    'seed-demo.sql', 'README.md',
    'Docs/sdks', 'Docs/postman-collection-b2b.json', 'Docs/postman-carga-contas-teste.json'
)
Export-Arquivo (Join-Path $raiz 'fontes') $fontes

# 2. documentacao/: Docs (com o índice Docs/README.md), Etapa1, Etapa2 e specs.
Export-Arquivo (Join-Path $raiz 'documentacao') @('Docs', 'Etapa1', 'Etapa2', 'specs')

# 3. Relatório e manual na raiz.
foreach ($doc in 'Relatorio-Tecnico-Autenticacao.md', 'Manual-Implementacao-Autenticacao.md') {
    Copy-Item (Join-Path $raiz "documentacao/Docs/$doc") (Join-Path $raiz $doc)
}

# 4. planejamento/: só PRD, RFC, TDD e ADR das pastas numeradas e de adrs/.
$plan = Join-Path $raiz 'planejamento'
$padraoArquivo = '^(prd|tdd)\.md$|^rfc-[^/\\]+\.md$|^adr-[^/\\]+\.md$'
$pastas = Get-ChildItem $Planejamento -Directory | Where-Object { $_.Name -match '^\d{3}-' -or $_.Name -eq 'adrs' }
foreach ($p in $pastas) {
    $arquivos = Get-ChildItem $p.FullName -File | Where-Object { $_.Name -match $padraoArquivo }
    if (-not $arquivos) { continue }
    $dest = Join-Path $plan $p.Name
    New-Item -ItemType Directory -Force $dest | Out-Null
    $arquivos | Copy-Item -Destination $dest
}

# 5. LEIA-ME.
$leiaMe = @"
# Entrega — Serviço de Autenticação (Identity-Service)

Pacote gerado em $data a partir do commit ``$commit``.

## Por onde começar

1. **``Relatorio-Tecnico-Autenticacao.md``** — o que o grupo fez, como fez e por quê
   (decisões, justificativas, testes, segurança, limitações).
2. **``Manual-Implementacao-Autenticacao.md``** — passo a passo para reproduzir o serviço
   localmente com Docker, do zero até o login funcionar. Rode os comandos **dentro de ``fontes/``**.

## Pastas

| Pasta | Conteúdo |
|---|---|
| ``fontes/`` | Código-fonte, testes, Dockerfile, docker-compose, ``.env.example``, workflows de CI/CD, ``seed-demo.sql`` e ``README.md`` do projeto. Inclui ``Docs/sdks`` e as coleções do Postman que o manual usa. |
| ``documentacao/`` | ``Docs/`` (índice em ``Docs/README.md``), ``Etapa1/`` (método de especificação para LLMs), ``Etapa2/`` (especificação v2 e validações) e ``specs/``. |
| ``planejamento/`` | Requisitos (PRD), propostas técnicas (RFC), planos técnicos (TDD) e decisões de arquitetura (ADR) das melhorias pós-MVP. |

## Caminhos citados nos documentos

O relatório e o manual foram escritos a partir da raiz do repositório. Ao ler:

- ``Docs/...``, ``Etapa1/...``, ``Etapa2/...`` e ``specs/...`` estão em ``documentacao/``;
- ``src/...``, ``tests/...``, ``README.md`` e os demais arquivos do projeto estão em ``fontes/``.

As cópias do relatório e do manual em ``documentacao/Docs/`` têm os links relativos para
``Etapa1/`` e ``Etapa2/`` funcionando.

## O que não está no pacote

Nenhum segredo: não há ``.env`` real, chave privada, senha nem token. O manual explica como
gerar uma chave RSA e um ``.env`` locais a partir do ``.env.example``.
"@
Set-Content -Path (Join-Path $raiz 'LEIA-ME.md') -Value $leiaMe -Encoding utf8

# 5b. Dado pessoal: só no conteúdo do zip (os arquivos do repositório não mudam).
#     Os valores vêm do ambiente e do Git, nunca escritos aqui:
#       ENTREGA_EMAIL_PESSOAL e ENTREGA_USUARIO_WINDOWS (opcionais, separados por ';'),
#       git config user.email, o e-mail do autor do commit da referência e $env:USERNAME.
$emailsPessoais = @(
    ($env:ENTREGA_EMAIL_PESSOAL -split ';')
    (& git -C $repo config --get user.email)
    (& git -C $repo log -1 --format=%ae $Ref)
) | Where-Object { $_ -and $_.Trim() -match '@' } | ForEach-Object { $_.Trim() } | Sort-Object -Unique
$usuariosWindows = @(
    ($env:ENTREGA_USUARIO_WINDOWS -split ';')
    $env:USERNAME
) | Where-Object { $_ -and $_.Trim() } | ForEach-Object { $_.Trim() } | Sort-Object -Unique
if (-not $emailsPessoais) { throw 'Nenhum e-mail pessoal para conferir: defina ENTREGA_EMAIL_PESSOAL.' }
if (-not $usuariosWindows) { throw 'Nenhum usuário do Windows para conferir: defina ENTREGA_USUARIO_WINDOWS.' }

$extensoesBinarias = '.pdf', '.png', '.jpg', '.jpeg', '.gif', '.ico', '.woff', '.woff2', '.zip', '.dll', '.exe'
$utf8 = [Text.UTF8Encoding]::new($false)
$trocados = 0
foreach ($f in Get-ChildItem $raiz -Recurse -File | Where-Object { $_.Extension -notin $extensoesBinarias }) {
    $original = [IO.File]::ReadAllText($f.FullName)
    $novo = $original
    foreach ($e in $emailsPessoais) {
        $novo = [regex]::Replace($novo, [regex]::Escape($e), '[e-mail removido]', 'IgnoreCase')
    }
    foreach ($u in $usuariosWindows) {
        $uu = [regex]::Escape($u)
        # Pasta do repositório na máquina de quem gerou as evidências -> C:\projeto
        $novo = [regex]::Replace($novo, "(?i)\b[a-z]:([\\/]+)Users\1$uu\1Documents\1Personal\1Identity-Service(?=[\\/""'\s<]|$)", { param($m) 'C:' + $m.Groups[1].Value + 'projeto' })
        # Demais caminhos com o nome do usuário (Windows e Git Bash) -> usuario
        $novo = [regex]::Replace($novo, "(?i)(\b[a-z]:|/[a-z])([\\/]+)Users\2$uu(?=[\\/""'\s<]|$)", { param($m) $(if ($m.Groups[1].Value.StartsWith('/')) { $m.Groups[1].Value } else { 'C:' }) + $m.Groups[2].Value + 'Users' + $m.Groups[2].Value + 'usuario' })
    }
    if ($novo -cne $original) {
        [IO.File]::WriteAllText($f.FullName, $novo, $utf8)
        $trocados++
    }
}
Write-Host "Dado pessoal removido em $trocados arquivo(s)."

# 6. Conferência do que não pode entrar.
$proibidos = Get-ChildItem $raiz -Recurse -Force | Where-Object {
    $rel = $_.FullName.Substring($raiz.Length + 1) -replace '\\', '/'
    ($rel -match '(^|/)\.env($|\.)' -and $rel -notmatch '(^|/)\.env\.example$') -or
    ($rel -match '\.(pem|key|pfx|p12)$') -or
    ($rel -match '(^|/)(bin|obj|\.git|scratch|\.aracne|\.tekumi)(/|$)')
}
if ($proibidos) {
    $proibidos | ForEach-Object { Write-Host "PROIBIDO: $($_.FullName)" }
    throw 'O pacote contém arquivos proibidos; nada foi gravado.'
}

# 7. Varredura de segredos (padrões do secret-scan.yml e do pre-commit), mais tokens comuns,
#    e de dado pessoal (e-mail e usuário do Windows lidos no passo 5b).
#    Como no CI, chaves PEM de teste em fontes/tests e em documentacao/Etapa2 são aceitas.
$achados = [System.Collections.Generic.List[string]]::new()
$padroes = [ordered]@{
    'chave privada PEM' = 'BEGIN (RSA |EC |OPENSSH )?PRIVATE KEY'
    'chave AWS'         = 'AKIA[0-9A-Z]{16}'
    'chave Resend'      = '\bre_[A-Za-z0-9]{16,}_[A-Za-z0-9]{8,}'
    'token GitHub'      = '\bgh[pousr]_[A-Za-z0-9]{30,}'
    'JWT literal'       = '\beyJ[A-Za-z0-9_-]{10,}\.eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}'
}
$textos = Get-ChildItem $raiz -Recurse -File | Where-Object { $_.Length -lt 5MB -and $_.Extension -notin '.pdf', '.png', '.jpg', '.jpeg', '.gif', '.ico', '.woff', '.woff2' }
foreach ($f in $textos) {
    $rel = $f.FullName.Substring($raiz.Length + 1) -replace '\\', '/'
    $conteudo = [IO.File]::ReadAllText($f.FullName)
    foreach ($nomePadrao in $padroes.Keys) {
        if ($conteudo -notmatch $padroes[$nomePadrao]) { continue }
        # Exceções do CI: chaves PEM e JWT de exemplo (assinatura fictícia) em testes e na especificação.
        $permitido = $nomePadrao -in 'chave privada PEM', 'JWT literal' -and $rel -match '^(fontes/tests/|documentacao/Etapa2/|fontes/\.github/workflows/secret-scan\.yml$)'
        $achados.Add(("{0} | {1} | {2}" -f ($(if ($permitido) { 'aceito (teste/CI)' } else { 'BLOQUEANTE' })), $nomePadrao, $rel))
    }
    foreach ($e in $emailsPessoais) {
        if ($conteudo.IndexOf($e, [StringComparison]::OrdinalIgnoreCase) -ge 0) { $achados.Add("BLOQUEANTE | e-mail pessoal | $rel") }
    }
    foreach ($u in $usuariosWindows) {
        if ($conteudo -match "(?im)(^|[\\/])$([regex]::Escape($u))([\\/]|$)") { $achados.Add("BLOQUEANTE | usuário do Windows em caminho | $rel") }
    }
    if ($rel -match '^fontes/docker-compose[^/]*\.yml$' -and $rel -ne 'fontes/docker-compose.infra.yml' -and $conteudo -match 'Password=[^$]') {
        $achados.Add("BLOQUEANTE | senha literal em docker-compose | $rel")
    }
}
Write-Host ''
Write-Host 'Varredura de segredos e de dado pessoal:'
if ($achados.Count -eq 0) { Write-Host '  nenhum achado' } else { $achados | ForEach-Object { Write-Host "  $_" } }
if ($achados | Where-Object { $_ -like 'BLOQUEANTE*' }) { throw 'Varredura de segredos encontrou achados bloqueantes; nada foi gravado.' }

# 8. Zip.
New-Item -ItemType Directory -Force $Saida | Out-Null
$zip = Join-Path (Resolve-Path $Saida) "$nome.zip"
if (Test-Path $zip) { Remove-Item $zip }
[IO.Compression.ZipFile]::CreateFromDirectory($raiz, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
Remove-Item -Recurse -Force $tmp

$tamanho = (Get-Item $zip).Length
Write-Host ''
Write-Host ("Pacote: {0} ({1:N1} MB)" -f $zip, ($tamanho / 1MB))
