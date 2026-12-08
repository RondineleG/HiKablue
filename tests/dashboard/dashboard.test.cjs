const { readFileSync } = require("node:fs");
const { createHash } = require("node:crypto");
const { join } = require("node:path");
const { after, before, test } = require("node:test");
const assert = require("node:assert/strict");
const { chromium } = require("playwright-core");

const app = "https://dashboard.example.test";
const issuer = "https://issuer.example.test";
const source = join(__dirname, "../../control-dotnet/VpnControl/wwwroot/operations");
const authentication = {
  clientId: "fixture-dashboard",
  redirectUri: app + "/operations",
  scope: "vpn.admin",
  authorizationEndpoint: issuer + "/authorize",
  tokenEndpoint: issuer + "/token",
};
let browser;

before(async () => {
  browser = await chromium.launch({ executablePath: process.env.CHROMIUM_PATH || "/usr/bin/chromium" });
});
after(() => browser?.close());

async function fixture(t, { permissions = { read: true }, expires = 30, invalidState, outage, legacy } = {}) {
  const context = await browser.newContext();
  t.after(() => context.close());
  const page = await context.newPage();
  let challenge;
  let callbackUrl;
  let exchangeCount = 0;
  const requestProblems = [];

  await page.route("**/*", async (route) => {
    const request = route.request();
    const url = new URL(request.url());
    const json = (body, status = 200) => route.fulfill({ status, json: body });

    if (url.origin === issuer && url.pathname === "/authorize") {
      const query = url.searchParams;
      challenge = query.get("code_challenge");
      if (query.get("scope") !== "vpn.admin" || query.get("code_challenge_method") !== "S256"
          || query.get("redirect_uri") !== authentication.redirectUri) requestProblems.push("authorization request");
      const response = new URL(authentication.redirectUri);
      response.search = new URLSearchParams({
        code: "fixture-code", state: invalidState ? "wrong" : query.get("state"),
      });
      callbackUrl = response.href;
      return route.fulfill({ status: 302, headers: { Location: callbackUrl } });
    }
    if (url.origin === issuer && url.pathname === "/token") {
      exchangeCount += 1;
      const headers = { "access-control-allow-origin": app };
      if (outage) return route.fulfill({ status: 503, headers });
      const body = new URLSearchParams(request.postData());
      const actual = createHash("sha256").update(body.get("code_verifier") ?? "").digest("base64url");
      if (actual !== challenge || body.get("code") !== "fixture-code" || request.headers().cookie) {
        requestProblems.push("token exchange");
      }
      return route.fulfill({ status: 200, headers, json: {
        access_token: "fixture-bearer", token_type: "Bearer", expires_in: expires,
      } });
    }
    if (url.origin === app && url.pathname === "/operations") {
      return route.fulfill({ contentType: "text/html", body: readFileSync(join(source, "index.html")) });
    }
    if (url.origin === app && url.pathname === "/operations/dashboard.js") {
      return route.fulfill({ contentType: "text/javascript", body: readFileSync(join(source, "dashboard.js")) });
    }
    if (url.origin === app && url.pathname === "/operations/config") {
      return json({ authentication: legacy ? null : authentication });
    }
    if (url.origin === app && url.pathname.startsWith("/v1/")) {
      if (request.headers().authorization !== "Bearer fixture-bearer" ||
          request.headers()["x-admin-token"]) requestProblems.push("API authentication");
      if (url.pathname === "/v1/admin/capabilities") return json(permissions, permissions ? 200 : 401);
      if (url.pathname === "/v1/nodes") return json({ data: [] });
      if (url.pathname === "/v1/admin/sessions") return json({ sessions: [{
        sessionId: "fixture-session", nodeId: "fixture-node", status: "active", expiresAt: new Date().toISOString(),
      }] });
    }
    return route.fulfill({ status: 404, body: "" });
  });

  await page.goto(authentication.redirectUri);
  return { page, callback: () => callbackUrl, exchangeCount: () => exchangeCount, requestProblems };
}

test("uses S256, strips the callback and renders reader-only controls", async (t) => {
  const { page, requestProblems, exchangeCount } = await fixture(t);
  await page.locator("#sign-in").click();
  await page.locator("#overview:visible").waitFor();
  assert.equal(page.url(), authentication.redirectUri);
  assert.equal(exchangeCount(), 1);
  assert.deepEqual(requestProblems, []);
  assert.equal(await page.locator("#sessions button").count(), 0);
  assert.equal(await page.evaluate(() => sessionStorage.length + localStorage.length), 0);
  await page.locator("#lock").click();
  assert.equal(await page.locator("#overview").isVisible(), false);
  assert.match(await page.locator("#status").textContent(), /Signed out/);
});

test("the callback can only consume one authentication attempt", async (t) => {
  const { page, callback, exchangeCount } = await fixture(t);
  await page.locator("#sign-in").click();
  await page.locator("#overview:visible").waitFor();
  assert.equal(exchangeCount(), 1);
  await page.goto(callback());
  await page.getByText("Sign-in could not be verified.", { exact: false }).waitFor();
  assert.equal(exchangeCount(), 1);
  assert.equal(page.url(), authentication.redirectUri);
  assert.equal(await page.locator("#overview").isVisible(), false);
});

test("a mismatching state is consumed without exchanging the code", async (t) => {
  const { page, exchangeCount } = await fixture(t, { invalidState: true });
  await page.locator("#sign-in").click();
  await page.getByText("Sign-in could not be verified.", { exact: false }).waitFor();
  assert.equal(exchangeCount(), 0);
  assert.equal(page.url(), authentication.redirectUri);
});

test("operator controls are isolated and expire with the session", async (t) => {
  const { page } = await fixture(t, { permissions: { revoke: true }, expires: 2 });
  await page.locator("#sign-in").click();
  await page.locator("#revoke-session:visible").waitFor();
  assert.equal(await page.locator("#approve-snapshot").isVisible(), false);
  assert.equal(await page.locator("#overview").isVisible(), false);
  await page.getByText("Session expired.", { exact: true }).waitFor();
  assert.equal(await page.locator("#revoke-session").isVisible(), false);
});

test("issuer outage clears the attempted sign-in", async (t) => {
  const { page } = await fixture(t, { outage: true });
  await page.locator("#sign-in").click();
  await page.getByText("The identity provider rejected the sign-in.").waitFor();
  assert.equal(await page.evaluate(() => sessionStorage.length), 0);
});

test("a bearer without operations permissions cannot unlock the dashboard", async (t) => {
  const { page } = await fixture(t, { permissions: null });
  await page.locator("#sign-in").click();
  await page.getByText("Session expired or permission denied.").waitFor();
  assert.equal(await page.locator("#toolbar").isVisible(), false);
});

test("legacy migration mode offers no password or shared-token field", async (t) => {
  const { page } = await fixture(t, { legacy: true });
  await page.getByText("OIDC sign-in is unavailable for this address.").waitFor();
  assert.equal(await page.locator("#sign-in").isVisible(), false);
  assert.equal(await page.locator("input[type=password]").count(), 0);
});
