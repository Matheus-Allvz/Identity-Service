import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, readdirSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import path from 'node:path';

import { ENVIRONMENTS, isAuthSafe, generateCurl, getCurrentEnv, setCurrentEnv } from '../js/api.js';
import { AWS_BASE_URL, resolveAwsBase, isAwsProxied } from '../js/config.js';
import * as cred from '../js/credentials.js';
import { classifyProbe, runDiagnosis, describeDiagnosis } from '../js/diagnostics.js';
import * as flow from '../js/flow.js';
import { ENDPOINT_CATALOG } from '../js/catalog.js';

const mem = () => { const m = new Map(); return { setItem: (k, v) => m.set(k, v), getItem: (k) => m.get(k) ?? null, removeItem: (k) => m.delete(k), m }; };

test('AC-001.1/1.2/1.3: ambiente AWS vem da config única', () => {
  assert.ok(ENVIRONMENTS.AWS && ENVIRONMENTS.VPS && ENVIRONMENTS.STG && ENVIRONMENTS.DEV && ENVIRONMENTS.LOC);
  assert.equal(ENVIRONMENTS.AWS.baseUrl, AWS_BASE_URL);
  assert.equal(getCurrentEnv().id, 'AWS');
});

test('AC-001.6: token só vai para a base do ambiente', () => {
  const b = 'https://a.example';
  assert.equal(isAuthSafe(b + '/x', { Authorization: 'Bearer t' }, b), true);
  assert.equal(isAuthSafe('https://evil.example/x', { Authorization: 'Bearer t' }, b), false);
  assert.equal(isAuthSafe('https://a.example.evil/x', { Authorization: 'Bearer t' }, b), false);
  assert.equal(isAuthSafe('https://evil.example/x', {}, b), true);
});

test('AC-002.1/2.4: classificação do diagnóstico', () => {
  assert.equal(classifyProbe({ corsOk: true }).kind, 'ok');
  assert.equal(classifyProbe({ corsOk: false, opaqueOk: true }).kind, 'cors');
  assert.equal(classifyProbe({ corsOk: false, opaqueOk: false }).kind, 'cert');
  assert.equal(classifyProbe({ corsOk: false }).kind, 'unknown');
});

test('AC-002.1: runDiagnosis distingue certificado de CORS', async () => {
  const certFail = async () => { throw new TypeError('Failed to fetch'); };
  assert.equal((await runDiagnosis('https://x', certFail)).kind, 'cert');
  const corsFail = async (u, o) => { if (o?.mode === 'no-cors') return { type: 'opaque' }; throw new TypeError('cors'); };
  assert.equal((await runDiagnosis('https://x', corsFail)).kind, 'cors');
  const ok = async () => ({ ok: true, status: 200 });
  assert.equal((await runDiagnosis('https://x', ok)).kind, 'ok');
});

test('AC-003.2/2.4: textos mostram origem, base e as duas causas', () => {
  const c = describeDiagnosis('cors', { baseUrl: 'https://b', origin: 'https://o' });
  assert.match(c.body, /https:\/\/o/); assert.match(c.body, /https:\/\/b/);
  const u = describeDiagnosis('unknown', { baseUrl: 'https://b', origin: 'https://o' });
  assert.match(u.body, /certificado/i); assert.match(u.body, /CORS/);
  assert.equal(describeDiagnosis('ok', {}), null);
});

test('AC-005.1/5.3/5.4: primeiro acesso e troca de senha', () => {
  assert.equal(flow.isFirstAccessRequired({ status: 403, data: { code: 'ERR-AUTH-011' } }), true);
  assert.equal(flow.isFirstAccessRequired({ status: 403, data: { code: 'ERR-CTX-007' } }), false);
  const r = flow.buildChangePasswordRequest({ email: 'a@b', currentPassword: 'x', newPassword: 'y' });
  assert.equal(r.path, '/api/v1/auth/change-password');
  assert.equal(Object.keys(r.headers).some((k) => k.toLowerCase() === 'authorization'), false);
  assert.deepEqual(r.body, { email: 'a@b', current_password: 'x', new_password: 'y' });
});

test('AC-005.6: 401 no login orienta reemissão', () => {
  assert.match(flow.describeLoginFailure({ status: 401 }), /reemiss/);
});

test('política de senha', () => {
  assert.equal(flow.checkPasswordPolicy('Abcdefghij1!', 'x').ok, true);
  assert.equal(flow.checkPasswordPolicy('curta', '').ok, false);
  assert.equal(flow.checkPasswordPolicy('Abcdefghij1!', 'Abcdefghij1!').ok, false);
});

test('AC-004.3: resumo do token', () => {
  const s = flow.summarizeClaims({ active_scope: 'BUYER', view_mode: 'SINGLE', exp: 1100, tenant_id: 't' }, 1000);
  assert.deepEqual(s, { kind: 'com contexto', expiresInSec: 100, company: 't', scope: 'BUYER' });
  assert.equal(flow.summarizeClaims({ view_mode: 'NONE', exp: 1 }, 0).kind, 'pré-contexto');
});

test('AC-004.7: refresh anterior fica consumido', () => {
  const s = flow.applyRefresh({ refreshToken: 'r1' }, { access_token: 'a2', refresh_token: 'r2' });
  assert.deepEqual(s.consumedRefreshTokens, ['r1']); assert.equal(s.refreshToken, 'r2');
});

test('AC-007.5: esperado x inesperado', () => {
  assert.equal(flow.classifyExpected({ status: 401, data: { code: 'ERR-AUTH-001' } }, flow.EXPECTED_ERRORS.wrongPassword), 'esperado');
  assert.equal(flow.classifyExpected({ status: 200, data: {} }, flow.EXPECTED_ERRORS.wrongPassword), 'inesperado');
  assert.equal(flow.classifyExpected({ status: 401, data: { code: 'ERR-AUTH-009' } }, flow.EXPECTED_ERRORS.wrongPassword), 'inesperado');
});

test('AC-006.4/6.5/6.6/6.7', () => {
  const st = flow.collectIds({ group_id: 'g', user_id: 'u' }, {});
  assert.deepEqual(st, { groupId: 'g', userId: 'u' });
  assert.equal('temporary_password' in flow.stripTemporaryPassword({ temporary_password: 'x', a: 1 }), false);
  assert.equal(flow.missingScope('PLATFORM_ADMIN', 'BUYER'), 'PLATFORM_ADMIN');
  assert.equal(flow.missingScope('BUYER', 'BUYER'), null);
  const cnpj = flow.generateCnpj(() => 0.5);
  assert.equal(cnpj.length, 14);
  assert.match(flow.generateTestEmail(), /@teste\.invalid$/);
});

test('AC-006.7: CNPJ gerado tem dígitos verificadores corretos', () => {
  const dv = (d, w) => { const r = d.reduce((a, n, i) => a + n * w[i], 0) % 11; return r < 2 ? 0 : 11 - r; };
  for (let i = 0; i < 20; i++) {
    const n = flow.generateCnpj().split('').map(Number);
    assert.equal(n[12], dv(n.slice(0, 12), [5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2]));
    assert.equal(n[13], dv(n.slice(0, 13), [6, 5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2]));
  }
});

test('AC-008.x: recuperação de senha', () => {
  const cat = [{ id: 'a' }, { id: 'b', recovery: true }];
  assert.equal(flow.visibleCatalog(cat, false).length, 1);
  assert.equal(flow.visibleCatalog(cat, true).length, 2);
  assert.equal(flow.normalizeResetCode('abcd1234'), 'ABCD-1234');
  assert.equal(flow.isValidResetCode('abcd-1234'), true);
  assert.equal(flow.isValidResetCode('abc'), false);
  assert.equal(flow.describeRecoveryResponse('request', { status: 202 }).kind, 'ok');
  assert.equal(flow.describeRecoveryResponse('confirm', { status: 204 }).kind, 'ok');
  assert.equal(flow.describeRecoveryResponse('request', { status: 404 }).kind, 'unavailable');
  assert.equal(flow.describeRecoveryResponse('request', { status: 405 }).kind, 'unavailable');
  assert.ok(ENDPOINT_CATALOG.filter((a) => a.recovery).length === 2);
});

test('AC-009.3/9.4/9.5: credenciais só em sessionStorage quando lembrar', () => {
  const st = mem();
  cred.setCredentials({ email: 'a@b', password: 'p' });
  cred.persistCredentials(false, st); assert.equal(st.m.size, 0);
  cred.persistCredentials(true, st); assert.equal(st.m.size, 1);
  cred.clearCredentials(st); assert.equal(st.m.size, 0); assert.equal(cred.getCredentials().password, '');
});

test('AC-009.6: máscara em curl e relatório', () => {
  const curl = generateCurl({ method: 'POST', url: 'https://x/l', headers: { Authorization: 'Bearer abc.def.ghi' }, body: { email: 'a@b', password: 'segredo', refresh_token: 'rt' } });
  assert.ok(!curl.includes('abc.def.ghi')); assert.ok(!curl.includes('segredo')); assert.ok(!curl.includes('"rt"'));
});

test('placeholders de credencial vêm dos campos, não do código (AC-009.7)', () => {
  cred.setCredentials({ email: 'x@y', password: 'zz' });
  assert.deepEqual(cred.fillCredentialPlaceholders({ email: '{{email}}', password: '{{password}}' }), { email: 'x@y', password: 'zz' });
});

test('AC-009.1/9.8: nenhuma credencial em pages/', () => {
  const root = path.join(path.dirname(fileURLToPath(import.meta.url)), '..');
  const files = [];
  const walk = (d) => readdirSync(d, { withFileTypes: true }).forEach((e) => {
    if (e.name === 'tests') return;
    const p = path.join(d, e.name);
    e.isDirectory() ? walk(p) : files.push(p);
  });
  walk(root);
  const bad = /@agrobrasil\.com\.br|SenhaForte|@b2b\.com|password:\s*'[^'{]/;
  for (const f of files) assert.ok(!bad.test(readFileSync(f, 'utf8')), `credencial em ${f}`);
});

test('AC-001.5: trocar ambiente é possível e volta ao AWS', () => {
  setCurrentEnv('DEV'); assert.equal(getCurrentEnv().id, 'DEV');
  setCurrentEnv('AWS'); assert.equal(getCurrentEnv().id, 'AWS');
});

test('ambientes: AWS é o padrão, rótulos da Q-5, e só a AWS leva PRD', () => {
  assert.equal(getCurrentEnv().id, 'AWS');
  assert.equal(ENVIRONMENTS.AWS.name, 'PRD (AWS, integração)');
  assert.equal(ENVIRONMENTS.VPS.name, 'VPS (legado)');
  assert.ok(!('PRD' in ENVIRONMENTS));
  assert.ok(!Object.values(ENVIRONMENTS).some((e) => e.id !== 'AWS' && /PRD|Produ/i.test(e.id + e.name + e.badge)));
});

test('catálogo: sem códigos duplicados e A18 a A25 coerentes com a main', () => {
  const codes = ENDPOINT_CATALOG.map((e) => e.code);
  assert.equal(new Set(codes).size, codes.length);
  const by = Object.fromEntries(ENDPOINT_CATALOG.map((e) => [e.code, e.id]));
  assert.equal(by.A19, 'a19-change-password');
  assert.equal(by.A21, 'a21-create-economic-group');
});

test('AWS pelo repasse /aws-api no domínio publicado e direta fora dele', () => {
  const pub = { hostname: 'pages-identity.matheus-alves.dev', origin: 'https://pages-identity.matheus-alves.dev' };
  assert.equal(resolveAwsBase(pub), 'https://pages-identity.matheus-alves.dev/aws-api');
  assert.equal(isAwsProxied(pub), true);
  const local = { hostname: 'localhost', origin: 'http://localhost:8099' };
  assert.equal(resolveAwsBase(local), AWS_BASE_URL);
  assert.equal(isAwsProxied(local), false);
  assert.equal(resolveAwsBase(undefined), AWS_BASE_URL);
});

test('token não vai fora da base do repasse', () => {
  const b = 'https://pages-identity.matheus-alves.dev/aws-api';
  assert.equal(isAuthSafe(b + '/api/v1/auth/me', { Authorization: 'Bearer t' }, b), true);
  assert.equal(isAuthSafe('https://pages-identity.matheus-alves.dev/index.html', { Authorization: 'Bearer t' }, b), false);
});

// --- C-076: marcadores {{...}} e ações indisponíveis ---
import { KNOWN_PLACEHOLDERS, findPlaceholders, resolvePlaceholders, describeMissing, isUnavailableIn, authHeaderFor, MISSING_HELP } from '../js/flow.js';

const FULL = {
  email: 'a@b.test', password: 'Pw-1234567890!', client_id: 'svc', client_secret: 'sec',
  token: 'tok', access_token: 'tok', refresh_token: 'rt-1',
  tenantId: 't1', userId: 'u1', groupId: 'g1', roleId: 'r1', cnpj: '11222333000181', suffix: 'x1', testEmail: 'x@teste.invalid'
};

test('C-076: todo marcador do catálogo (A01 a A25) é conhecido e tem ajuda', () => {
  for (const ep of ENDPOINT_CATALOG) {
    for (const k of findPlaceholders(JSON.stringify(ep))) {
      assert.ok(KNOWN_PLACEHOLDERS.includes(k), `${ep.code} usa {{${k}}} que o playground não preenche`);
      assert.ok(MISSING_HELP[k] || ['cnpj', 'suffix', 'testEmail'].includes(k), `${ep.code}: sem ajuda para {{${k}}}`);
    }
  }
});

test('C-076: com a sessão preenchida nenhuma ação sai com marcador cru', () => {
  for (const ep of ENDPOINT_CATALOG) {
    const r = resolvePlaceholders(JSON.stringify({ p: ep.path, b: ep.body }), FULL);
    assert.deepEqual(r.missing, [], `${ep.code} ficou com marcador sem valor`);
    assert.ok(!/\{\{\w+\}\}/.test(r.text), `${ep.code} saiu com marcador cru`);
  }
});

test('C-076: sem login, as ações com sessão/ids não saem (nada de {{refresh_token}} cru)', () => {
  const refresh = ENDPOINT_CATALOG.find((e) => e.id === 'a06-refresh');
  const r = resolvePlaceholders(JSON.stringify(refresh.body), { ...FULL, refresh_token: undefined });
  assert.deepEqual(r.missing, ['refresh_token']);
  assert.match(describeMissing(r.missing), /faça login/i);
  const ok = resolvePlaceholders(JSON.stringify(refresh.body), FULL);
  assert.deepEqual(JSON.parse(ok.text), { refresh_token: 'rt-1' });
  // vazio também conta como faltando
  assert.deepEqual(resolvePlaceholders('{{token}}', { token: '' }).missing, ['token']);
  assert.deepEqual(resolvePlaceholders('{{naoexiste}}', {}).missing, ['naoexiste']);
});

test('C-076: a cada refresh o novo refresh_token substitui o anterior', () => {
  const body = '{"refresh_token":"{{refresh_token}}"}';
  assert.equal(JSON.parse(resolvePlaceholders(body, { refresh_token: 'rt-1' }).text).refresh_token, 'rt-1');
  assert.equal(JSON.parse(resolvePlaceholders(body, { refresh_token: 'rt-2' }).text).refresh_token, 'rt-2');
});

test('C-076: senhas com aspas ou barra continuam JSON válido', () => {
  const r = resolvePlaceholders('{"password":"{{password}}"}', { password: 'a"b\c' });
  assert.equal(JSON.parse(r.text).password, 'a"b\c');
});

test('C-076: Authorization só em rota que exige token (refresh, login e troca de senha são anônimos)', () => {
  const by = (id) => ENDPOINT_CATALOG.find((e) => e.id === id);
  assert.equal(authHeaderFor(by('a06-refresh'), 'tok'), '');
  assert.equal(authHeaderFor(by('a04-login'), 'tok'), '');
  assert.equal(authHeaderFor(by('a19-change-password'), 'tok'), '');
  assert.equal(authHeaderFor(by('a15-openapi'), 'tok'), '');
  assert.equal(authHeaderFor(by('a14-me'), 'tok'), 'Bearer tok');
  assert.equal(authHeaderFor(by('a14-me'), null), '');
});

test('C-076: openapi.json fica indisponível no ambiente AWS e disponível nos demais', () => {
  const openapi = ENDPOINT_CATALOG.find((e) => e.id === 'a15-openapi');
  assert.equal(isUnavailableIn(openapi, 'AWS'), true);
  assert.equal(isUnavailableIn(openapi, 'VPS'), false);
  assert.match(openapi.unavailableNote, /gateway da AWS/);
  assert.equal(ENDPOINT_CATALOG.filter((e) => isUnavailableIn(e, 'AWS')).length, 1);
});
