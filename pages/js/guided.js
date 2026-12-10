/**
 * Fluxo feliz guiado (REQ-004, REQ-005): JWKS, login, primeiro acesso, contexto,
 * me, troca de contexto, refresh e logout. A tela fica em index.html (#guided-*).
 */
import { executeRequest, fetchJwks, generateCurl, getCurrentEnv } from './api.js?v=20261209b';
import { getCredentials } from './credentials.js?v=20261209b';
import { isFirstAccessRequired, describeLoginFailure, applyRefresh } from './flow.js?v=20261209b';

export const GUIDED_STEPS = [
  { id: 'jwks', label: '1. Buscar o JWKS' },
  { id: 'login', label: '2. Login pré-contexto (primeiro acesso, se pedido)' },
  { id: 'context', label: '3. Ativar contexto (empresa e escopo)' },
  { id: 'me', label: '4. Consultar /me' },
  { id: 'switch', label: '5. Trocar de contexto' },
  { id: 'refresh', label: '6. Renovar com refresh' },
  { id: 'logout', label: '7. Logout e conferir o token revogado' }
];

const esc = (t) => String(t ?? '').replace(/[&<>"]/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]));

export function createGuided(ctx) {
  const st = Object.fromEntries(GUIDED_STEPS.map((s) => [s.id, 'pending']));
  let pickedCtx = { tenant: null, scope: null };
  let oldToken = null;
  let session = { refreshToken: null, consumedRefreshTokens: [] };

  const $ = (id) => document.getElementById(id);

  function reset() {
    GUIDED_STEPS.forEach((s) => (st[s.id] = 'pending'));
    oldToken = null;
    session = { refreshToken: null, consumedRefreshTokens: [] };
    render();
    const d = $('guided-detail');
    if (d) d.classList.add('hidden');
  }

  function isEnabled(i) {
    return i === 0 || st[GUIDED_STEPS[i - 1].id] === 'done';
  }

  function render() {
    const ol = $('guided-steps');
    if (!ol) return;
    ol.innerHTML = GUIDED_STEPS.map((s, i) => {
      const status = st[s.id];
      const badge = { pending: '○', done: '✔ concluída', fail: '✖ falhou', running: '… executando' }[status];
      const color = { pending: 'text-slate-400', done: 'text-emerald-400', fail: 'text-red-400', running: 'text-amber-300' }[status];
      return `<li class="flex items-center justify-between gap-2 text-[11px]">
        <span class="text-slate-200">${esc(s.label)}</span>
        <span class="flex items-center gap-2"><span class="${color} font-mono">${badge}</span>
        <button data-step="${s.id}" class="guided-run px-2 py-1 rounded bg-indigo-600 hover:bg-indigo-500 disabled:opacity-40 disabled:cursor-not-allowed text-white" ${isEnabled(i) && status !== 'running' ? '' : 'disabled'}>Executar</button></span>
      </li>`;
    }).join('');
    ol.querySelectorAll('.guided-run').forEach((b) => b.addEventListener('click', () => run(b.dataset.step)));
    renderCtxPicker();
  }

  function renderCtxPicker() {
    const box = $('guided-ctx');
    if (!box) return;
    const list = ctx.getContexts();
    const needs = ['context', 'switch'].some((k) => st[k] !== 'done') && list.length > 0 && st.login === 'done';
    if (!needs) {
      box.classList.add('hidden');
      return;
    }
    box.classList.remove('hidden');
    const options = list.flatMap((c) =>
      (c.available_scopes || []).map(
        (sc) => `<option value="${esc(c.tenant_id)}|${esc(sc)}">${esc(c.legal_name || c.tenant_id)} — ${esc(sc)}</option>`
      )
    );
    box.innerHTML = `<label for="guided-ctx-select" class="block text-[11px] text-slate-300 mb-0.5">Empresa e escopo para a etapa de contexto</label>
      <select id="guided-ctx-select" class="w-full bg-slate-900 border border-white/15 text-slate-200 text-xs font-mono rounded-lg px-2 py-1.5">${options.join('')}</select>`;
    const sel = $('guided-ctx-select');
    if (pickedCtx.tenant) sel.value = `${pickedCtx.tenant}|${pickedCtx.scope}`;
    const read = () => {
      const [t, sc] = sel.value.split('|');
      pickedCtx = { tenant: t, scope: sc };
    };
    sel.addEventListener('change', read);
    read();
  }

  function show(res, label) {
    ctx.renderResponse(res);
    const d = $('guided-detail');
    if (!d) return;
    const req = res._req || {};
    const curl = req.url ? generateCurl({ method: req.method, url: req.url, headers: req.headers || {}, body: req.body || null }) : '';
    d.classList.remove('hidden');
    d.innerHTML = `<div class="text-slate-400">${esc(label)} → <b class="text-slate-100">${esc(res.status)}</b> ${esc(res.data?.code || '')}</div>
      <div>correlation_id: ${esc(String(res.correlationId).split(',')[0].trim())}</div>
      ${curl ? `<pre class="whitespace-pre-wrap mt-1 text-slate-400">${esc(curl)}</pre>` : ''}
      ${res.status >= 400 || res.status === 0 ? `<div class="text-red-300 mt-1">${esc(JSON.stringify(res.data ?? res.statusText))}</div>` : ''}`;
  }

  async function call({ method, path, headers = {}, body = null }) {
    const res = await executeRequest({ method, path, headers, body });
    res._req = { method, url: `${getCurrentEnv().baseUrl}${path}`, headers, body };
    return res;
  }

  async function run(id) {
    st[id] = 'running';
    render();
    let ok = false;
    try {
      ok = await steps[id]();
    } catch (e) {
      ctx.toast(`Erro na etapa: ${e.message}`, 'error');
    }
    st[id] = ok ? 'done' : 'fail';
    render();
  }

  const steps = {
    async jwks() {
      const jwks = await fetchJwks(getCurrentEnv().baseUrl);
      const good = !!jwks?.keys?.length;
      const d = $('guided-detail');
      d.classList.remove('hidden');
      d.textContent = good ? `JWKS com ${jwks.keys.length} chave(s): kid ${jwks.keys[0].kid}` : 'Falha ao obter o JWKS (veja o aviso de certificado ou CORS).';
      return good;
    },
    async login() {
      const { email, password } = getCredentials();
      if (!email || !password) {
        ctx.toast('Preencha e-mail e senha em "Credenciais".', 'warn');
        return false;
      }
      const res = await call({ method: 'POST', path: '/api/v1/auth/login', headers: { 'Content-Type': 'application/json' }, body: { email, password } });
      show(res, 'Login');
      if (isFirstAccessRequired(res)) {
        ctx.openFirstAccess(() => run('login'));
        ctx.toast(describeLoginFailure(res), 'warn');
        return false;
      }
      if (res.status === 200 && res.data?.access_token) {
        await ctx.applyLogin(res);
        session.refreshToken = res.data.refresh_token || null;
        return true;
      }
      ctx.toast(describeLoginFailure(res), 'error');
      return false;
    },
    async context() {
      if (!pickedCtx.tenant) {
        if (ctx.state().bearerToken) return true;
        ctx.toast('Nenhuma empresa disponível para ativar.', 'warn');
        return false;
      }
      return doSwitch(pickedCtx.tenant, pickedCtx.scope, 'Ativar contexto');
    },
    async me() {
      const res = await call({ method: 'GET', path: '/api/v1/auth/me', headers: { Authorization: `Bearer ${ctx.state().activeToken}` } });
      show(res, '/me');
      return res.status === 200;
    },
    async switch() {
      const list = ctx.getContexts();
      const alt = list.flatMap((c) => (c.available_scopes || []).map((sc) => ({ t: c.tenant_id, sc }))).find((o) => o.t !== ctx.state().selectedTenantId || o.sc !== ctx.state().selectedScope);
      const target = alt || { t: ctx.state().selectedTenantId, sc: ctx.state().selectedScope };
      return doSwitch(target.t, target.sc, 'Trocar contexto');
    },
    async refresh() {
      const rt = ctx.state().refreshToken;
      if (!rt) {
        ctx.toast('Faça login primeiro: não há refresh_token na sessão.', 'warn');
        return false;
      }
      const res = await call({ method: 'POST', path: '/api/v1/auth/refresh', headers: { 'Content-Type': 'application/json' }, body: { refresh_token: rt } });
      show(res, 'Refresh');
      if (res.status === 200 && res.data?.access_token) {
        session.refreshToken = rt;
        session = applyRefresh(session, res.data);
        await ctx.applyTokens(res);
        const d = $('guided-detail');
        d.insertAdjacentHTML('beforeend', `<div class="text-amber-300 mt-1">Refresh anterior consumido (uso único): ${session.consumedRefreshTokens.length}</div>`);
        return true;
      }
      return false;
    },
    async logout() {
      oldToken = ctx.state().activeToken;
      const res = await call({ method: 'POST', path: '/api/v1/auth/logout', headers: { Authorization: `Bearer ${oldToken}` } });
      show(res, 'Logout');
      if (res.status >= 300) return false;
      const check = await call({ method: 'GET', path: '/api/v1/auth/me', headers: { Authorization: `Bearer ${oldToken}` } });
      const revoked = check.status === 401;
      ctx.clearSessionKeepCredentials();
      show(check, 'Token anterior após o logout');
      const d = $('guided-detail');
      d.insertAdjacentHTML('afterbegin', `<div class="${revoked ? 'text-emerald-400' : 'text-red-400'} mb-1">${revoked ? 'O token anterior deixou de valer (401).' : 'O token anterior ainda foi aceito: inesperado.'}</div>`);
      return revoked;
    }
  };

  async function doSwitch(tenant, scope, label) {
    const res = await call({
      method: 'POST', path: '/api/v1/auth/switch-context',
      headers: { 'Content-Type': 'application/json', Authorization: `Bearer ${ctx.state().activeToken}` },
      body: { target_tenant_id: tenant, target_scope: scope, view_mode: 'SINGLE' }
    });
    show(res, label);
    if (res.status === 200 && res.data?.access_token) {
      ctx.state().selectedTenantId = tenant;
      ctx.state().selectedScope = scope;
      await ctx.applyTokens(res);
      return true;
    }
    return false;
  }

  document.getElementById('btn-guided-reset')?.addEventListener('click', reset);
  render();
  return { reset, run, render, markLoginDone: () => { st.login = 'done'; render(); } };
}
