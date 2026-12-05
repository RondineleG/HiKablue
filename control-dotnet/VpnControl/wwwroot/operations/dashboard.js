"use strict";

const id = (name) => document.getElementById(name);
const unlock = id("unlock");
const credential = id("credential");
const status = id("status");
let adminToken = "";
let generation = 0;
const number = new Intl.NumberFormat();
const clock = new Intl.DateTimeFormat(undefined, { dateStyle: "short", timeStyle: "medium" });

async function api(path, method = "GET") {
  const response = await fetch(path, {
    method,
    headers: { "X-Admin-Token": adminToken },
    cache: "no-store",
    redirect: "error",
  });
  if (!response.ok) throw new Error(`Request failed (HTTP ${response.status})`);
  return response.json();
}

function cell(row, value) {
  const element = row.insertCell();
  element.textContent = value ?? "—";
  return element;
}

function clear(message = "") {
  generation += 1;
  adminToken = "";
  credential.value = "";
  id("nodes").replaceChildren();
  id("sessions").replaceChildren();
  id("overview").hidden = true;
  id("toolbar").hidden = true;
  unlock.hidden = false;
  status.textContent = message;
  credential.focus();
}

async function refresh() {
  const current = ++generation;
  status.textContent = "Loading…";
  id("refresh").disabled = true;
  try {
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
      const button = document.createElement("button");
      button.textContent = "Revoke";
      button.className = "quiet";
      button.disabled = session.status === "revoking";
      button.onclick = async () => {
        if (!window.confirm(`Revoke session ${session.sessionId}?`)) return;
        button.disabled = true;
        try {
          await api(`/v1/sessions/${encodeURIComponent(session.sessionId)}`, "DELETE");
          if (current === generation) await refresh();
        } catch (error) {
          if (current === generation) {
            status.textContent = error.message;
            button.disabled = false;
          }
        }
      };
      action.append(button);
    }
    id("limit").hidden = !sessions.truncated;
    id("overview").hidden = false;
    id("toolbar").hidden = false;
    unlock.hidden = true;
    status.textContent = `${nodes.data.length} nodes · ${sessions.sessions.length} live sessions`;
  } catch (error) {
    if (current === generation) clear(error.message);
  } finally {
    id("refresh").disabled = false;
  }
}

unlock.addEventListener("submit", (event) => {
  event.preventDefault();
  adminToken = credential.value;
  credential.value = "";
  refresh();
});
id("refresh").addEventListener("click", refresh);
id("lock").addEventListener("click", () => clear());
