"use strict";

const id = (name) => document.getElementById(name);
const status = id("status");
const attemptKey = "hikablue.operations.pkce";
const attemptLifetime = 5 * 60 * 1000;
const number = new Intl.NumberFormat();
const clock = new Intl.DateTimeFormat(undefined, { dateStyle: "short", timeStyle: "medium" });
let authentication;
let accessToken = "";
let expirationTimer;
let generation = 0;

function base64Url(bytes) {
  return btoa(String.fromCharCode(...bytes)).replaceAll("+", "-").replaceAll("/", "_").replace(/=+$/, "");
}

async function startSignIn() {
  try {
    const state = base64Url(crypto.getRandomValues(new Uint8Array(32)));
    const verifier = base64Url(crypto.getRandomValues(new Uint8Array(32)));
    const digest = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(verifier));
    sessionStorage.setItem(attemptKey, JSON.stringify({ state, verifier, started: Date.now() }));
    const url = new URL(authentication.authorizationEndpoint);
    url.search = new URLSearchParams({
      client_id: authentication.clientId,
      response_type: "code",
      redirect_uri: authentication.redirectUri,
      scope: authentication.scope,
      state,
      code_challenge_method: "S256",
      code_challenge: base64Url(new Uint8Array(digest)),
    });
    location.assign(url);
  } catch {
    clear("Could not start sign-in.");
  }
}

async function completeSignIn(query, attempt) {
  const age = Date.now() - (attempt?.started ?? 0);
  if (!attempt || age < 0 || age > attemptLifetime || query.getAll("state").length !== 1
      || query.get("state") !== attempt.state || query.has("error") || query.getAll("code").length !== 1
      || !query.get("code") || !/^[A-Za-z0-9_-]{43}$/.test(attempt.verifier)) {
    throw new Error("Sign-in could not be verified. Start a new session.");
  }
  const response = await fetch(authentication.tokenEndpoint, {
    method: "POST",
    body: new URLSearchParams({
      grant_type: "authorization_code",
      client_id: authentication.clientId,
      redirect_uri: authentication.redirectUri,
      code_verifier: attempt.verifier,
      code: query.get("code"),
    }),
    credentials: "omit",
    cache: "no-store",
    redirect: "error",
    referrerPolicy: "no-referrer",
  });
  if (!response.ok) throw new Error("The identity provider rejected the sign-in.");
  const { access_token, expires_in, token_type } = await response.json();
  if (typeof access_token !== "string" || !access_token || token_type?.toLowerCase() !== "bearer"
      || !Number.isSafeInteger(expires_in) || expires_in <= 0) {
    throw new Error("The identity provider returned an invalid session.");
  }
  accessToken = access_token;
  expirationTimer = setTimeout(() => clear("Session expired."), Math.min(900, expires_in) * 1000);
  await refresh();
}

async function api(path, method = "GET", body) {
  const headers = { Authorization: `Bearer ${accessToken}` };
  if (body !== undefined) headers["Content-Type"] = "application/json";
  const response = await fetch(path, {
    method,
    headers,
    body: body === undefined ? undefined : JSON.stringify(body),
    cache: "no-store",
    redirect: "error",
    mode: "same-origin",
    credentials: "omit",
  });
  if (response.status === 401) throw new Error("Session expired or permission denied.");
  if (!response.ok) throw new Error(`Request failed (HTTP ${response.status})`);
  return method === "GET" ? response.json() : undefined;
}

function cell(row, value) {
  const element = row.insertCell();
  element.textContent = value ?? "—";
  return element;
}

function clear(message = "") {
  generation += 1;
  accessToken = "";
  clearTimeout(expirationTimer);
  for (const name of ["nodes", "sessions"]) id(name).replaceChildren();
  for (const name of ["overview", "toolbar", "revoke-session", "approve-snapshot"]) id(name).hidden = true;
  id("revoke-session").reset();
  id("approve-snapshot").reset();
  id("sign-in").hidden = !authentication;
  status.textContent = message;
}

async function performMutation(path, method, body, message) {
  const current = generation;
  try {
    await api(path, method, body);
    if (current !== generation) return;
    await refresh();
    if (accessToken) status.textContent = message;
  } catch (error) {
    if (current !== generation) return;
    if (error.message === "Session expired or permission denied.") clear(error.message);
    else status.textContent = error.message;
  }
}

function revoke(sessionId) {
  if (!sessionId || !window.confirm(`Revoke session ${sessionId}?`)) return;
  return performMutation(`/v1/sessions/${encodeURIComponent(sessionId)}`, "DELETE", undefined, "Revocation requested.");
}

async function refresh() {
  const current = ++generation;
  status.textContent = "Loading…";
  id("refresh").disabled = true;
  try {
    const permissions = await api("/v1/admin/capabilities");
    if (current !== generation) return;
    id("toolbar").hidden = false;
    id("sign-in").hidden = true;
    id("revoke-session").hidden = !permissions.revoke || permissions.read;
    id("approve-snapshot").hidden = !permissions.approveSnapshot;
    id("overview").hidden = !permissions.read;
    if (!permissions.read) {
      status.textContent = "Signed in.";
      return;
    }

    const [nodes, sessions] = await Promise.all([api("/v1/nodes"), api("/v1/admin/sessions")]);
    if (current !== generation) return;
    const nodesTable = id("nodes");
    nodesTable.replaceChildren();
    for (const node of nodes.data) {
      const row = nodesTable.insertRow();
      cell(row, node.nodeId);
      cell(row, node.engineHealthy ? "Healthy" : "Degraded");
      for (const key of ["peers", "rx_bytes", "tx_bytes"]) {
        const count = node.metrics?.[key];
        cell(row, typeof count === "number" ? number.format(count) : null);
      }
      cell(row, clock.format(new Date(node.lastSeen)));
    }
    const sessionsTable = id("sessions");
    sessionsTable.replaceChildren();
    for (const session of sessions.sessions) {
      const row = sessionsTable.insertRow();
      for (const value of [session.sessionId, session.nodeId, session.status, session.virtualIp]) cell(row, value);
      cell(row, clock.format(new Date(session.expiresAt)));
      const action = cell(row, "");
      if (permissions.revoke) {
        const button = document.createElement("button");
        button.textContent = "Revoke";
        button.className = "quiet";
        button.disabled = session.status === "revoking";
        button.onclick = () => revoke(session.sessionId);
        action.append(button);
      }
    }
    id("limit").hidden = !sessions.truncated;
    status.textContent = `${nodes.data.length} nodes · ${sessions.sessions.length} live sessions`;
  } catch (error) {
    if (current === generation) clear(error.message);
  } finally {
    if (current === generation) id("refresh").disabled = false;
  }
}

async function initialize() {
  const query = new URLSearchParams(location.search);
  const callback = ["code", "state", "error"].some((key) => query.has(key));
  try {
    let attempt;
    if (callback) {
      history.replaceState(null, "", location.pathname);
      const saved = sessionStorage.getItem(attemptKey);
      sessionStorage.removeItem(attemptKey);
      attempt = JSON.parse(saved);
    }
    const response = await fetch("/operations/config", { cache: "no-store", redirect: "error" });
    if (!response.ok) throw new Error("The operations dashboard configuration is unavailable.");
    ({ authentication } = await response.json());
    if (!authentication || authentication.redirectUri !== location.origin + location.pathname) {
      authentication = undefined;
      clear("OIDC sign-in is unavailable for this address.");
      return;
    }
    if (callback) await completeSignIn(query, attempt);
    else clear();
  } catch (error) {
    clear(error.message === "Failed to fetch" ? "The identity provider or dashboard is unavailable." : error.message);
  }
}

id("sign-in").addEventListener("click", startSignIn);
id("refresh").addEventListener("click", refresh);
id("lock").addEventListener("click", () => {
  clear("Signed out.");
  if (authentication?.logoutEndpoint) {
    const url = new URL(authentication.logoutEndpoint);
    url.search = new URLSearchParams({ client_id: authentication.clientId,
      post_logout_redirect_uri: authentication.redirectUri });
    location.assign(url);
  }
});
id("revoke-session").addEventListener("submit", (event) => {
  event.preventDefault();
  revoke(id("session-id").value.trim());
});
id("approve-snapshot").addEventListener("submit", (event) => {
  event.preventDefault();
  if (!window.confirm("Approve this exact snapshot binding?")) return;
  const revision = Number(id("snapshot-revision").value);
  if (!Number.isSafeInteger(revision) || revision < 1) {
    status.textContent = "Enter a valid snapshot revision.";
    return;
  }
  const node = encodeURIComponent(id("snapshot-node").value.trim());
  const command = encodeURIComponent(id("snapshot-command").value.trim());
  performMutation(`/v1/nodes/${node}/snapshots/${command}/authorize`, "POST", {
    backendInstanceId: id("snapshot-backend").value.trim(),
    revision,
    sha256: id("snapshot-sha").value,
    reason: id("snapshot-reason").value.trim(),
  }, "Snapshot approved.");
});
window.addEventListener("pagehide", () => clear());
initialize();
