"use strict";
// Painel do administrador. Tudo é montado com textContent (nunca innerHTML),
// porque nomes de arquivos e de usuários vêm de fora e não podem virar código.

const state = { view: "status", user: null, setupNeeded: false, message: null };
const root = document.getElementById("app");

function h(tag, attrs, ...children) {
  const el = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs || {})) {
    if (k === "class") el.className = v;
    else if (k.startsWith("on")) el.addEventListener(k.slice(2), v);
    else if (v === true) el.setAttribute(k, "");
    else if (v !== false && v != null) el.setAttribute(k, v);
  }
  for (const c of children.flat()) {
    if (c == null || c === false) continue;
    el.append(c.nodeType ? c : document.createTextNode(String(c)));
  }
  return el;
}

async function api(method, path, body) {
  const options = { method, headers: { "X-Painel": "1" }, credentials: "same-origin" };
  if (body !== undefined) {
    options.headers["Content-Type"] = "application/json";
    options.body = JSON.stringify(body);
  }
  const response = await fetch(path, options);
  let data = null;
  try { data = await response.json(); } catch (_) { /* sem corpo */ }
  if (response.status === 401 && state.user) { state.user = null; render(); }
  if (!response.ok) throw new Error((data && data.error) || "Não foi possível concluir a operação.");
  return data;
}

function flash(text, ok) { state.message = { text, ok: !!ok }; }
function messageBox() {
  if (!state.message) return null;
  const m = state.message;
  return h("div", { class: "msg " + (m.ok ? "ok" : "error") }, m.text);
}

async function act(fn, okText) {
  try { await fn(); if (okText) flash(okText, true); else state.message = null; }
  catch (e) { flash(e.message, false); }
  render();
}

const fmtDate = (iso) => iso ? new Date(iso).toLocaleString("pt-BR") : "—";
function fmtSize(n) {
  if (n == null) return "—";
  if (n < 1024) return n + " B";
  if (n < 1048576) return (n / 1024).toFixed(1) + " KB";
  if (n < 1073741824) return (n / 1048576).toFixed(1) + " MB";
  return (n / 1073741824).toFixed(1) + " GB";
}
const ACTIONS = {
  Created: "Criado", Modified: "Alterado", Renamed: "Renomeado", Deleted: "Apagado", Restored: "Restaurado",
  UserAdded: "Usuário criado", UserRemoved: "Usuário removido", UserBlocked: "Usuário bloqueado",
  UserUnblocked: "Usuário desbloqueado", PermissionChanged: "Permissão alterada",
  RemoteAccessChanged: "Acesso remoto alterado", PasswordChanged: "Senha trocada",
  LoginOk: "Entrou", LoginFailed: "Falha de login", LoginLocked: "Conta bloqueada por tentativas",
  TrashEmptied: "Lixeira esvaziada", VersionPurged: "Versão eliminada", IntegrityAlert: "Alerta de integridade",
};
const LEVELS = { Read: "Somente leitura", Edit: "Leitura e edição" };

// ---------- Entrada ----------
function loginView() {
  const name = h("input", { id: "name", autocomplete: "username" });
  const password = h("input", { id: "password", type: "password", autocomplete: state.setupNeeded ? "new-password" : "current-password" });
  const submit = async (ev) => {
    ev.preventDefault();
    await act(async () => {
      if (state.setupNeeded) {
        await api("POST", "/api/setup", { name: name.value, password: password.value });
        state.setupNeeded = false;
      }
      const r = await api("POST", "/api/login", { name: name.value, password: password.value });
      state.user = r.name; state.view = "status"; state.message = null;
    });
  };
  return h("div", { class: "card login" },
    h("h2", {}, state.setupNeeded ? "Primeiro acesso: criar o administrador" : "Entrar no painel"),
    state.setupNeeded ? h("p", { class: "muted" }, "Escolha o nome e a senha da conta de administrador. A senha precisa ter pelo menos 10 caracteres.") : null,
    messageBox(),
    h("form", { onsubmit: submit },
      h("label", { for: "name" }, "Usuário"), name,
      h("label", { for: "password" }, "Senha"), password,
      h("p", {}, h("button", { class: "btn primary", type: "submit" }, state.setupNeeded ? "Criar e entrar" : "Entrar"))));
}

// ---------- Telas ----------
async function statusView() {
  const s = await api("GET", "/api/status");
  const r = s.lastResult;
  return h("div", {},
    h("h2", {}, "Estado do servidor"),
    h("div", { class: "grid" },
      stat("Arquivos acompanhados", s.liveFiles),
      stat("Itens na lixeira", s.trashItems),
      stat("Espaço livre no disco", fmtSize(s.freeBytes)),
      stat("Última conferência", fmtDate(s.lastRunUtc), true),
      stat("Prazo da lixeira e versões", s.retentionDays + " dias")),
    h("div", { class: "card" },
      h("p", {}, h("strong", {}, "Pasta compartilhada: "), s.share),
      h("p", {}, h("strong", {}, "Dados internos: "), s.data, h("span", { class: "muted" }, "  (fora do compartilhamento; usuários comuns não alcançam)")),
      r ? h("p", { class: "muted" }, `Última conferência: ${r.created} criado(s), ${r.modified} alterado(s), ${r.renamed} renomeado(s), ${r.deleted} apagado(s), ${r.skipped} adiado(s), ${r.errors} erro(s).`) : null,
      s.lastError ? h("div", { class: "msg error" }, "Erro na última conferência: " + s.lastError) : null,
      h("button", { class: "btn", onclick: () => act(() => api("POST", "/api/sync"), "Conferência concluída.") }, "Conferir agora")));
}
function stat(label, value, small) {
  return h("div", { class: "stat" }, h("div", { class: "label" }, label), h("div", { class: "value" + (small ? " small" : "") }, value));
}

async function usersView() {
  const users = await api("GET", "/api/users");
  const name = h("input", { id: "nu-name", autocomplete: "off" });
  const pass = h("input", { id: "nu-pass", type: "password", autocomplete: "new-password" });
  const admin = h("input", { id: "nu-admin", type: "checkbox" });
  return h("div", {},
    h("h2", {}, "Usuários"),
    messageBox(),
    h("div", { class: "card" },
      h("table", {},
        h("thead", {}, h("tr", {}, ["Nome", "Tipo", "Situação", "Acesso de fora", "Ações"].map((t) => h("th", {}, t)))),
        h("tbody", {}, users.map((u) => h("tr", {},
          h("td", {}, u.name),
          h("td", {}, u.isAdmin ? "Administrador" : "Usuário"),
          h("td", {}, h("span", { class: "tag " + (u.enabled ? "ok" : "bad") }, u.enabled ? "Ativo" : "Bloqueado")),
          h("td", {}, u.isAdmin ? h("span", { class: "muted" }, "Sempre") :
            h("span", { class: "tag " + (u.remoteAccess ? "ok" : "") }, u.remoteAccess ? "Liberado" : "Negado")),
          h("td", {}, h("div", { class: "actions" },
            h("button", { class: "btn small", onclick: () => act(() => api("POST", `/api/users/${encodeURIComponent(u.name)}/enabled`, { value: !u.enabled }), u.enabled ? "Usuário bloqueado." : "Usuário desbloqueado.") }, u.enabled ? "Bloquear" : "Desbloquear"),
            u.isAdmin ? null : h("button", { class: "btn small", onclick: () => act(() => api("POST", `/api/users/${encodeURIComponent(u.name)}/remote`, { value: !u.remoteAccess }), "Acesso de fora atualizado.") }, u.remoteAccess ? "Negar acesso de fora" : "Liberar acesso de fora"),
            h("button", { class: "btn small", onclick: () => {
              const p = prompt(`Nova senha para ${u.name} (mínimo 10 caracteres):`);
              if (p) act(() => api("POST", `/api/users/${encodeURIComponent(u.name)}/password`, { password: p }), "Senha trocada.");
            } }, "Trocar senha"),
            h("button", { class: "btn small danger", onclick: () => {
              if (confirm(`Remover o usuário ${u.name}? Os arquivos e o histórico dele permanecem.`))
                act(() => api("DELETE", `/api/users/${encodeURIComponent(u.name)}`), "Usuário removido.");
            } }, "Remover")))))))),
    h("div", { class: "card" },
      h("h2", {}, "Adicionar usuário"),
      h("div", { class: "row" },
        h("div", {}, h("label", { for: "nu-name" }, "Nome (3 a 32: letras, números, . - _)"), name),
        h("div", {}, h("label", { for: "nu-pass" }, "Senha (mínimo 10 caracteres)"), pass),
        h("div", {}, h("label", { for: "nu-admin" }, "Administrador"), admin),
        h("div", {}, h("button", { class: "btn primary", onclick: () =>
          act(() => api("POST", "/api/users", { name: name.value, password: pass.value, isAdmin: admin.checked }), "Usuário criado.") }, "Adicionar")))));
}

async function permissionsView() {
  const users = (await api("GET", "/api/users")).filter((u) => !u.isAdmin);
  if (!state.permUser || !users.some((u) => u.name === state.permUser)) state.permUser = users[0]?.name;
  const selected = users.find((u) => u.name === state.permUser);
  const picker = h("select", { onchange: (e) => { state.permUser = e.target.value; render(); } },
    users.map((u) => h("option", { value: u.name, selected: u.name === state.permUser }, u.name)));
  const folder = h("input", { id: "pf", placeholder: "ex.: Financeiro ou Financeiro/2026 (vazio = tudo)" });
  const level = h("select", { id: "pl" }, Object.entries(LEVELS).map(([v, t]) => h("option", { value: v }, t)));
  return h("div", {},
    h("h2", {}, "Permissões por pasta"),
    messageBox(),
    users.length === 0 ? h("div", { class: "empty card" }, "Ainda não há usuários comuns. Administradores acessam tudo. Crie usuários na tela \"Usuários\".") :
    h("div", {},
      h("div", { class: "card" },
        h("div", { class: "row" }, h("div", {}, h("label", {}, "Usuário"), picker)),
        h("p", { class: "muted" }, "Vale a pasta liberada mais específica. O que não estiver liberado fica sem acesso."),
        Object.keys(selected.folders).length === 0 ? h("div", { class: "empty" }, "Nenhuma pasta liberada para este usuário.") :
        h("table", {},
          h("thead", {}, h("tr", {}, ["Pasta", "Nível", ""].map((t) => h("th", {}, t)))),
          h("tbody", {}, Object.entries(selected.folders).map(([f, lv]) => h("tr", {},
            h("td", {}, f === "" ? "(todas as pastas)" : f),
            h("td", {}, LEVELS[lv] || lv),
            h("td", {}, h("button", { class: "btn small danger", onclick: () =>
              act(() => api("POST", `/api/users/${encodeURIComponent(selected.name)}/folders`, { folder: f, level: "None" }), "Acesso removido.") }, "Remover"))))))),
      h("div", { class: "card" },
        h("h2", {}, "Liberar uma pasta"),
        h("div", { class: "row" },
          h("div", {}, h("label", { for: "pf" }, "Pasta"), folder),
          h("div", {}, h("label", { for: "pl" }, "Nível"), level),
          h("div", {}, h("button", { class: "btn primary", onclick: () =>
            act(() => api("POST", `/api/users/${encodeURIComponent(selected.name)}/folders`, { folder: folder.value, level: level.value }), "Pasta liberada.") }, "Liberar")))))
  );
}

async function historyView() {
  const f = state.historyFilter || (state.historyFilter = { user: "", action: "", path: "" });
  const qs = new URLSearchParams();
  if (f.user) qs.set("user", f.user);
  if (f.action) qs.set("action", f.action);
  if (f.path) qs.set("path", f.path);
  qs.set("limit", "300");
  const entries = await api("GET", "/api/history?" + qs);
  const user = h("input", { value: f.user, placeholder: "todos" });
  const path = h("input", { value: f.path, placeholder: "parte do caminho" });
  const action = h("select", {}, h("option", { value: "" }, "todas"),
    Object.entries(ACTIONS).map(([v, t]) => h("option", { value: v, selected: v === f.action }, t)));
  return h("div", {},
    h("h2", {}, "Histórico"),
    h("div", { class: "card" },
      h("div", { class: "row" },
        h("div", {}, h("label", {}, "Usuário"), user),
        h("div", {}, h("label", {}, "Ação"), action),
        h("div", {}, h("label", {}, "Caminho"), path),
        h("div", {}, h("button", { class: "btn primary", onclick: () => {
          state.historyFilter = { user: user.value.trim(), action: action.value, path: path.value.trim() }; render();
        } }, "Filtrar"))),
      entries.length === 0 ? h("div", { class: "empty" }, "Nada registrado com esses filtros.") :
      h("table", {},
        h("thead", {}, h("tr", {}, ["Data e hora", "Usuário", "Ação", "Caminho", "Detalhes"].map((t) => h("th", {}, t)))),
        h("tbody", {}, entries.map((e) => h("tr", {},
          h("td", {}, fmtDate(e.timeUtc)),
          h("td", {}, e.user),
          h("td", {}, h("span", { class: "tag " + (e.action === "IntegrityAlert" || e.action === "LoginLocked" ? "warn" : "") }, ACTIONS[e.action] || e.action)),
          h("td", {}, e.path),
          h("td", { class: "muted" }, e.details)))))));
}

async function trashView() {
  const items = await api("GET", "/api/trash");
  const path = h("input", { id: "vp", placeholder: "caminho do arquivo, ex.: Financeiro/balanco.xlsx", value: state.versionPath || "" });
  let versions = null;
  if (state.versionPath) {
    try { versions = await api("GET", "/api/versions?path=" + encodeURIComponent(state.versionPath)); }
    catch (e) { flash(e.message, false); }
  }
  return h("div", {},
    h("h2", {}, "Lixeira e versões"),
    messageBox(),
    h("div", { class: "card" },
      h("div", { class: "row" },
        h("p", { class: "muted" }, `Itens apagados ficam guardados por 30 dias. Só o administrador esvazia a lixeira.`),
        h("button", { class: "btn danger", onclick: () => {
          if (confirm("Esvaziar a lixeira por inteiro? Os arquivos apagados NÃO poderão mais ser recuperados."))
            act(() => api("POST", "/api/trash/empty"), "Lixeira esvaziada.");
        } }, "Esvaziar lixeira")),
      items.length === 0 ? h("div", { class: "empty" }, "A lixeira está vazia.") :
      h("table", {},
        h("thead", {}, h("tr", {}, ["Arquivo", "Apagado por", "Apagado em", "Some em", "Tamanho", ""].map((t) => h("th", {}, t)))),
        h("tbody", {}, items.map((t) => h("tr", {},
          h("td", {}, t.path), h("td", {}, t.deletedBy), h("td", {}, fmtDate(t.deletedUtc)),
          h("td", {}, fmtDate(t.expiresUtc)), h("td", {}, fmtSize(t.length)),
          h("td", {}, h("button", { class: "btn small", onclick: () =>
            act(async () => { const r = await api("POST", `/api/trash/${t.id}/restore`); flash("Restaurado em: " + r.path, true); }) }, "Restaurar"))))))),
    h("div", { class: "card" },
      h("h2", {}, "Versões de um arquivo"),
      h("div", { class: "row" },
        h("div", {}, h("label", { for: "vp" }, "Arquivo"), path),
        h("div", {}, h("button", { class: "btn primary", onclick: () => { state.versionPath = path.value.trim(); state.message = null; render(); } }, "Ver versões"))),
      versions == null ? null : versions.length === 0 ? h("div", { class: "empty" }, "Nenhuma versão encontrada para esse caminho.") :
      h("table", {},
        h("thead", {}, h("tr", {}, ["Guardada em", "Tamanho", ""].map((t) => h("th", {}, t)))),
        h("tbody", {}, versions.map((v) => h("tr", {},
          h("td", {}, fmtDate(v.timeUtc)), h("td", {}, fmtSize(v.length)),
          h("td", {}, h("div", { class: "actions" },
            h("button", { class: "btn small", onclick: () =>
              act(async () => { const r = await api("POST", `/api/versions/${v.id}/restore`); flash("Restaurado em: " + r.path, true); }) }, "Restaurar"),
            h("button", { class: "btn small danger", onclick: () => {
              if (confirm("Eliminar esta versão antes do prazo? Não há como desfazer."))
                act(() => api("DELETE", `/api/versions/${v.id}`), "Versão eliminada.");
            } }, "Eliminar")))))))));
}

const VIEWS = [["status", "Estado", statusView], ["users", "Usuários", usersView], ["permissions", "Permissões", permissionsView],
               ["history", "Histórico", historyView], ["trash", "Lixeira e versões", trashView]];

async function render() {
  root.replaceChildren();
  if (!state.user) {
    try { state.setupNeeded = (await api("GET", "/api/setup-needed")).needed; } catch (_) { /* segue */ }
    root.append(loginView());
    return;
  }
  const current = VIEWS.find((v) => v[0] === state.view) || VIEWS[0];
  const nav = h("nav", {}, VIEWS.map(([id, label]) => h("button", {
    class: id === state.view ? "active" : "", onclick: () => { state.view = id; state.message = null; render(); } }, label)));
  const header = h("header", {}, h("h1", {}, "Servidor de Arquivos — Painel do administrador"),
    h("span", { class: "muted" }, "Conectado como " + state.user),
    h("button", { class: "btn small", onclick: async () => { try { await api("POST", "/api/logout"); } catch (_) {} state.user = null; render(); } }, "Sair"));
  const main = h("main", {});
  root.append(header, nav, main);
  try { main.append(await current[2]()); }
  catch (e) { main.append(h("div", { class: "msg error" }, e.message)); }
}

(async () => {
  try { state.user = (await api("GET", "/api/me")).name; } catch (_) { state.user = null; }
  render();
})();
