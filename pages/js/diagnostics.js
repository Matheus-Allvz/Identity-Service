/**
 * Diagnóstico de conexão: certificado/rede x CORS (REQ-002, REQ-003).
 * Lógica pura; o fetch é injetado para teste.
 */

/**
 * Classifica o resultado de duas sondas:
 *  - `cors`: fetch normal (lê a resposta). Passou => tudo certo.
 *  - `opaque`: fetch no-cors. Concluiu => o TLS foi aceito (a falha anterior é CORS).
 *     Rejeitou => certificado não aceito, rede ou serviço fora do ar.
 * Retorna { kind: 'ok' | 'cert' | 'cors' | 'unknown' }.
 */
export function classifyProbe({ corsOk, opaqueOk, isHttps = true }) {
  if (corsOk) return { kind: 'ok' };
  if (opaqueOk === true) return { kind: 'cors' };
  if (opaqueOk === false) return { kind: isHttps ? 'cert' : 'unknown' };
  return { kind: 'unknown' };
}

export async function runDiagnosis(baseUrl, fetchImpl = globalThis.fetch) {
  const isHttps = /^https:/i.test(baseUrl);
  let corsOk = false;
  try {
    const r = await fetchImpl(`${baseUrl}/health/live`, { method: 'GET', cache: 'no-store', headers: { Accept: 'application/json' } });
    corsOk = !!r && (r.ok || typeof r.status === 'number');
  } catch (_) {
    corsOk = false;
  }
  if (corsOk) return classifyProbe({ corsOk: true, isHttps });

  let opaqueOk;
  try {
    await fetchImpl(`${baseUrl}/health/live`, { method: 'GET', mode: 'no-cors', cache: 'no-store' });
    opaqueOk = true;
  } catch (_) {
    opaqueOk = false;
  }
  return classifyProbe({ corsOk: false, opaqueOk, isHttps });
}

/** Textos em português para cada resultado (AC-002.2, AC-002.4, AC-002.6, AC-003.2). */
export function describeDiagnosis(kind, { baseUrl, origin }) {
  const isFile = origin === 'null' || origin === 'file://' || !origin;
  const fileHint = isFile
    ? ' Você abriu a página como arquivo local: o navegador envia origem nula e o CORS tende a bloquear. Use o endereço publicado da página.'
    : '';
  if (kind === 'cert') {
    return {
      title: 'Certificado do ambiente não aceito (ou ambiente fora do ar)',
      body:
        `O navegador não conseguiu abrir ${baseUrl}. O ambiente de integração usa um certificado autoassinado. ` +
        'Abra o endereço em outra aba, escolha "Avançado" e "Continuar mesmo assim", depois volte e clique em "Já aceitei, testar de novo". ' +
        'Aceitar vale só para este navegador, e o endereço do ambiente de testes não é o definitivo.',
      link: baseUrl,
      retry: true
    };
  }
  if (kind === 'cors') {
    return {
      title: 'CORS bloqueado',
      body:
        `O ambiente respondeu, mas o navegador bloqueou a leitura. Origem desta página: ${origin || '(nula)'}. Base chamada: ${baseUrl}.${fileHint} ` +
        `Se a base chamada termina em /aws-api, o repasse da VPS não está respondendo: avise quem mantém o Caddy. Senão, pedido para a infraestrutura (gateway): liberar a origem "${origin}" (sem curinga) em OPTIONS e nas respostas, com os cabeçalhos Authorization, Content-Type, X-Correlation-Id e os métodos GET, POST, PATCH, PUT, DELETE.`,
      link: null,
      retry: true
    };
  }
  if (kind === 'unknown') {
    return {
      title: 'Não foi possível identificar a causa',
      body:
        `Duas causas são possíveis para ${baseUrl}: (1) certificado não aceito, o passo é abrir o endereço em outra aba e aceitar o aviso; ` +
        `(2) CORS, o passo é pedir a liberação da origem ${origin || '(nula)'}.${fileHint}`,
      link: baseUrl,
      retry: true
    };
  }
  return null;
}
