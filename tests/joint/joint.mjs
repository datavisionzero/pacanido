import assert from "node:assert/strict";
import { execFile, execFileSync, spawn } from "node:child_process";
import { createServer as httpServer, request } from "node:http";
import { promisify } from "node:util";
import { randomBytes } from "node:crypto";
import { mkdirSync, openSync, readFileSync, writeFileSync, unlinkSync } from "node:fs";
import { createServer } from "node:net";
import { resolve } from "node:path";
import { setTimeout as sleep } from "node:timers/promises";
import { chromium } from "@playwright/test";
import { createBucket, png, listObjects } from "./support/images.ts";
import { filmDefinition, publishProfile } from "./support/profile.ts";

const project = process.argv[2];
assert.match(project, /^joint-[a-f0-9]{20}$/);
const secret = () => randomBytes(20).toString("hex");
const loopback = "127.0.0.1";
const previewRace = process.env.PREVIEWS === "1";
const withMedia = previewRace || process.env.MEDIA === "1";
const root = process.cwd();
const log = openSync("services.log", "a", 0o600);
const env = { PATH: process.env.PATH, HOME: root, DOTNET_CLI_TELEMETRY_OPTOUT: "1" };
const children = new Set();
const gaps = new Set();
const gap = (message) => {
  gaps.add(message);
  console.log("OPEN", message);
};
let phase, browser;
function step(name) {
  console.log("RUN", (phase = name));
}
function run(cmd, args, options = {}) {
  return execFileSync(cmd, args, { stdio: ["pipe", "pipe", log], encoding: "utf8", ...options })?.trim();
}
function launch(dll, settings) {
  const child = spawn("dotnet", [dll], { env: { ...env, ...settings }, stdio: ["ignore", log, log] });
  children.add(child);
  child.once("exit", () => children.delete(child));
  return child;
}
async function stop(child) {
  if (!children.has(child)) return;
  const exited = new Promise((done) => child.once("exit", done));
  child.kill();
  const timer = setTimeout(() => child.kill("SIGKILL"), 6000);
  await exited;
  clearTimeout(timer);
}
async function port() {
  const socket = createServer();
  await new Promise((done) => socket.listen(0, loopback, done));
  const number = socket.address().port;
  socket.close();
  return number;
}
async function wait(check, timeout = 45000) {
  const end = Date.now() + timeout;
  do {
    const value = await check();
    if (value) return value;
    await sleep(250);
  } while (Date.now() < end);
  throw new Error("timeout");
}
async function ready(url, child) {
  await wait(async () => {
    if (child && !children.has(child)) throw new Error("startup");
    return fetch(url, { redirect: "error" }).then(
      (r) => r.ok,
      () => false,
    );
  });
}
function container(name, image, target, settings, args = []) {
  const id = project + "-" + name;
  run(
    "docker",
    [
      "run",
      "--pull=never",
      "--rm",
      "-d",
      "--name",
      id,
      "-p",
      loopback + "::" + target,
      ...Object.keys(settings).flatMap((k) => ["-e", k]),
      image,
      ...args,
    ],
    { env: { ...process.env, ...settings } },
  );
  return run("docker", ["port", id, String(target)]).split(":")[1];
}
function client(base, token, defaults = {}) {
  return async (path, body, method = body === undefined ? "GET" : "POST", extra = {}, expected) => {
    const headers = { ...defaults, ...extra };
    if (token) headers.Authorization = "Bearer " + token;
    if (Buffer.isBuffer(body)) headers["Content-Type"] = "image/png";
    else if (body !== undefined) {
      headers["Content-Type"] = "application/json";
      body = JSON.stringify(body);
    }
    const res = await fetch(base + path, {
      method,
      headers,
      body,
      redirect: "error",
      signal: AbortSignal.timeout(30000),
    });
    const bytes = Buffer.from(await res.arrayBuffer());
    const value = res.headers.get("content-type")?.includes("json") ? JSON.parse(bytes) : bytes;
    if (expected ? expected !== res.status : !res.ok) {
      const code = /^[a-z_]+$/.test(value.code) ? value.code : "unexpected";
      throw new Error("HTTP " + res.status + " " + code);
    }
    if (path.endsWith("/logo") && res.ok) assert.equal(res.headers.get("etag"), '"' + value.revision + '"');
    return value;
  };
}

async function shareFixture(existing) {
  step("PostgreSQL, RustFS, Metashare TestHost and Chromium");
  const db = existing?.db ?? secret(),
    setupCode = secret(),
    instance = secret();
  const pg =
    existing?.pg ??
    container("pg", "postgres:18-alpine", 5432, {
      POSTGRES_PASSWORD: db,
      POSTGRES_USER: "metashare",
      POSTGRES_DB: "metashare",
    });
  const accessKey = secret().slice(0, 16),
    secretKey = secret();
  const storage = existing
    ? null
    : container(
        "s3",
        "rustfs/rustfs:1.0.4",
        9000,
        { RUSTFS_ACCESS_KEY: accessKey, RUSTFS_SECRET_KEY: secretKey },
        ["/data"],
      );
  const s3 = existing?.s3 ?? {
    endpoint: "http://127.0.0.1:" + storage,
    region: "us-east-1",
    accessKey,
    secretKey,
  };
  await ready(s3.endpoint + "/health");
  const database = existing ? "second" : "metashare";
  const bucket = existing ? project + "-second" : project;
  if (existing) run("docker", ["exec", project + "-pg", "createdb", "-U", "metashare", database]);
  await createBucket(s3, bucket);
  const http = await port(),
    url = "http://127.0.0.1:" + http;
  writeFileSync("setup-" + database, setupCode);
  async function start() {
    const host = launch("host/metashare-testhost.dll", {
      METASHARE_DATABASE_NAME: database,
      METASHARE_DATABASE_HOST: loopback,
      METASHARE_DATABASE_PORT: pg,
      METASHARE_DATABASE_PASSWORD: db,
      METASHARE_PUBLIC_URL: url,
      METASHARE_HTTP_PORT: String(http),
      METASHARE_WEB_ROOT: resolve("share/web/dist"),
      METASHARE_SETUP_CODE_FILE: resolve("setup-" + database),
      METASHARE_TEST_HOST_INSTANCE: instance,
      METASHARE_S3_ENDPOINT: s3.endpoint,
      METASHARE_S3_REGION: s3.region,
      METASHARE_S3_BUCKET: bucket,
      METASHARE_S3_ACCESS_KEY: accessKey,
      METASHARE_S3_SECRET_KEY: secretKey,
      METASHARE_S3_PATH_STYLE: "true",
    });
    await ready(url + "/readyz", host);
    assert.equal((await client(url)("/test-host/instance")).instance, instance);
    return host;
  }
  const host = await start();
  browser ??= await chromium.launch();
  const anonymous = client(url + "/api/web/");
  async function member(role) {
    const login = { username: "joint-" + role, password: secret() };
    if (role === "admin") await anonymous("setup", { setupCode, shareName: "Joint", administrator: login });
    else {
      const invite = await admin.api.post("/api/web/admin/invitations", { data: { role } });
      assert.equal(invite.status(), 201);
      await anonymous("registration", {
        ...login,
        invitationToken: decodeURIComponent((await invite.json()).link.split("#")[1]),
      });
    }
    const context = await browser.newContext({ baseURL: url, locale: "en-US" });
    await context.route("**/*", (route) =>
      new URL(route.request().url()).origin === url ? route.continue() : route.abort(),
    );
    const api = context.request;
    const loginResult = await api.post("/api/web/session", { data: login });
    assert.ok(loginResult.ok());
    const headers = { "X-Metashare-CSRF": (await loginResult.json()).csrfToken };
    await context.setExtraHTTPHeaders(headers);
    const page = await context.newPage();
    page.setDefaultTimeout(8000);
    const key = await api.post("/api/web/account/api-keys", {
      headers,
      data: {
        name: "Joint",
        permissions: role === "reader" ? ["read"] : ["read", "contribute", "manage_submissions"],
      },
    });
    assert.equal(key.status(), 201);
    const {
      key: { id },
      secret: credential,
    } = await key.json();
    return { api, page, headers, id, credential, call: client(url + "/api/contributions/v1/", credential) };
  }
  const admin = await member("admin");
  const author = await member("contributor"),
    reader = await member("reader");
  return { db, pg, start, host, url, admin, author, reader, s3, endpoint: url + "/api/" };
}

async function serverFixture(share) {
  step("pacanido discovery and isolated library");
  const server = "http://127.0.0.1:" + (await port());
  const username = "operator",
    password = secret();
  const settings = { PACANIDO_MEDIA: resolve("media"), PACANIDO_DATA: resolve("data"), ASPNETCORE_URLS: server };
  mkdirSync("media");
  run("dotnet", ["bin/Pacanido.dll", "create-admin", username], {
    input: password + "\n",
    env: { ...env, ...settings },
  });
  async function start() {
    const child = launch("bin/Pacanido.dll", settings);
    await ready(server + "/api/discovery", child);
    return child;
  }
  const child = await start();
  const login = async (credentials) => client(server)("/api/login", credentials);
  const api = client(server, (await login({ username, password })).token);
  const info = await api("/admin/editor/libraries");
  assert.equal(info.libraries.length, 0);
  async function library(name) {
    const folder = resolve("media", name);
    mkdirSync(folder);
    if (name === "Joint" && withMedia) {
      run("ffmpeg", [
        "-v",
        "error",
        "-f",
        "lavfi",
        "-i",
        "testsrc2=size=480x270:rate=24",
        "-t",
        "5",
        "-c:v",
        "libx264",
        resolve(folder, "private.mp4"),
      ]);
    }
    const { id } = await api("/admin/libraries", { name, folders: [folder] });
    const edit = (path, ...args) => api("/admin/libraries/" + id + path, ...args);
    return { id, edit, folder };
  }
  const local = await library("Personal");
  const { id, edit, folder } = await library("Joint");
  const viewer = { username: "viewer", password: secret() };
  const user = await api("/admin/users", viewer);
  await edit("/grants/user/" + user.id, { enabled: true }, "PUT");
  const play = client(server + "/api/media/libraries/" + id, (await login(viewer)).token);
  const endpoint = share.endpoint;
  const { id: plugin } = await api("/admin/metadata-sources", {
    endpoint,
    name: "Joint",
    apiKey: share.reader.credential,
    libraries: [],
  });
  const config = { mode: "metashare", plugin, endpoint };
  const input = { server, username, password, library: id, plugin, endpoint, key: share.author.credential };
  return { api, edit, folder, local, play, id, config, input, start, child, features: info.features };
}

async function main() {
  const share = await shareFixture();
  const server = await serverFixture(share);
  if (["server", "mac"].includes(process.env.LEGACY)) {
    step("old server lacks library-wide binding but supports checked catalog edits");
    assert.ok(!server.features.includes("libraryMode"));
    await server.edit("/metashare", undefined, "GET", {}, 404);
    const row = await server.edit("/videos", { fields: { title: "Local" }, locked: false });
    assert.equal((await server.play("/videos/" + row.id)).title, "Local");
    if (process.env.LEGACY === "mac") {
      assert.ok(!server.features.includes("catalogAliases"));
      server.input.video = row.id;
      server.input.legacyTitle = "Saved on the Mac";
      await nativeAction(server, "start");
      await wait(async () => (await server.play("/videos/" + row.id)).title === server.input.legacyTitle);
    }
    return;
  }
  if (process.env.LEGACY === "share") {
    step("old share uses installed Standard and refuses unavailable custom profile");
    const caps = await share.reader.call("capabilities");
    assert.ok(!caps.recordReadProof && !caps.studioLogoArtwork && !caps.profile.exportAvailable);
    const old = await server.edit("/metashare/preview", server.config);
    assert.equal(old.review.profileSource, "installed");
    await publishProfile(share.admin.api, filmDefinition());
    await server.api("/admin/metadata-sources/" + server.config.plugin + "/refresh", {});
    const denied = await server.edit("/metashare/preview", server.config, "POST", {}, 409);
    assert.equal(denied.code, "profile_changed");
    assert.equal((await server.edit("/metashare")).mode, "personal");
    return;
  }
  if (process.env.CONTEXTS === "1") return contexts(share, server);
  await catalog(server);
  await cases(share, server);
}
function terminate() {
  for (const child of children) child.kill("SIGKILL");
  process.exit(130);
}
function driver(p, action, status, expectedError) {
  step("Swift driver " + action + " -> " + status);
  writeFileSync("driver/input.json", JSON.stringify(p.input), { mode: 0o600 });
  try {
    run("bash", ["editor/Scripts/metashare-driver.sh", resolve("driver"), action], {
      timeout: 180000,
      stdio: ["ignore", log, log],
    });
  } catch (error) {
    const { code, status: actual } = JSON.parse(readFileSync("driver/output.json"));
    if (expectedError && actual === "error" && code === expectedError) return;
    if (code && /^[a-z_]+$/.test(code)) console.error("Driver error", code);
    if (code === "Changed on server. Review your edits before reloading.") console.error("Local revision changed");
    if (code === "Review the proposal again.") console.error("Proposal review invalidated");
    throw error;
  } finally {
    unlinkSync("driver/input.json");
  }
  process.env.EDITOR_DRIVER_SKIP_BUILD = "1";
  assert.ok(!expectedError);
  const result = JSON.parse(readFileSync("driver/output.json"));
  assert.equal(result.status, status);
  return result;
}
const idem = () => ({ "Idempotency-Key": secret() });
const match = (row) => ({ "If-Match": '"' + row.revision + '"' });
const meta = "/metashare";
async function configure(edit, config) {
  const { confirmation } = await edit(meta + "/preview", config);
  return edit(meta, { ...config, confirmation }, "PUT");
}
async function cycle(p, restart = true, error = null) {
  // Change only the deadline. The actual hosted worker fetches and commits the graph.
  if (restart) await stop(p.child);
  run("sqlite3", [
    "-cmd",
    ".timeout 5000",
    "data/pacanido.sqlite",
    "UPDATE metashare SET due=0 WHERE due IS NOT NULL",
  ]);
  if (restart) p.child = await p.start();
  const status = await wait(async () => {
    const row = await p.edit(meta);
    return row.nextCheck !== 0 && row;
  });
  if ((status.error ?? null) !== error) {
    console.error("Worker", status.error ?? "no error");
    assert.fail();
  }
}
async function decide(s, id, action) {
  step("Chromium " + action);
  const page = s.admin.page;
  await page.goto("/review/submissions/" + id);
  const button = (scope) => scope.getByRole("button", { name: action, exact: true });
  await button(page).click();
  const dialog = page.getByRole("dialog");
  if (action !== "Approve")
    await dialog.getByRole("textbox", { name: /What to change|Reason/ }).fill("Review title");
  const posted = page.waitForResponse(
    (r) => r.request().method() === "POST" && r.url().includes("/review/submissions/" + id + "/"),
  );
  await button(dialog).click();
  assert.ok((await posted).ok());
}
async function correct(s, id, title) {
  step("Chromium author correction");
  const page = s.author.page;
  await page.goto("/contributions/submissions/" + id);
  await page.getByRole("link", { name: "Revise and resubmit" }).click();
  await page.getByRole("heading", { name: "Revise submission", level: 1 }).waitFor();
  const linked = page.getByRole("button", { name: "Edit details of Harbor" });
  if (await linked.isVisible()) await linked.click();
  await page.getByRole("textbox", { name: "Title", exact: true }).fill(title);
  if (await page.getByRole("dialog").isVisible())
    await page.getByRole("button", { name: "Done", exact: true }).click();
  await page.getByRole("button", { name: "Preview changes" }).click();
  await page.getByRole("button", { name: "Submit for review" }).click();
  await page.getByRole("heading", { name: "Revision submitted" }).waitFor();
}
async function cases(s, p) {
  step("Read-only profile discovery and cancellation");
  mkdirSync("driver");
  const preview = await p.edit(meta + "/preview", p.config);
  assert.equal(preview.review.profileSource, "download");
  assert.equal((await p.edit(meta)).mode, "personal");
  assert.equal(preview.review.before.revision, preview.review.after.revision);
  const caps = await s.reader.call("capabilities");
  assert.equal(caps.profile.exportAvailable, true);
  const def = filmDefinition();
  step("publish a custom profile and invalidate Standard confirmation");
  const profile = await publishProfile(s.admin.api, def);
  await p.api("/admin/metadata-sources/" + p.config.plugin + "/refresh", {});
  await p.edit(meta, { ...p.config, confirmation: preview.confirmation }, "PUT", {}, 412);
  const next = await p.edit(meta + "/preview", p.config);
  assert.equal(next.review.after.id, profile.id);
  assert.equal((await p.edit(meta)).profile.id, preview.review.before.id);
  const native = !!process.env.APP;
  if (!native) assert.equal(driver(p, "bind", "bound").profileSource, "download");
  const title = "Harbor";
  const files = [];
  if (withMedia) {
    step("synthetic media scan and assignment");
    // Prevent asynchronous local artwork writes between prepare and submit.
    // The later remote cover is still downloaded and checked through playback.
    await p.edit("/processing", { generatePreviews: false, generateSprites: false }, "PATCH");
    const file = await wait(async () => {
      const rows = (await p.edit("/snapshot")).items;
      return rows.find((r) => r.kind === "files" && r.data.analysis)?.data;
    }, 180000);
    files.push({ id: file.id, fileRevision: file.revision, versionLabel: "Local" });
  }
  const video = await p.edit("/videos", {
    fields: { title },
    files,
    locked: false,
    associations: [
      { kind: "people", name: "Robin", role: "Actor", sortOrder: 1 },
      { kind: "studios", name: "Beacon" },
    ],
  });
  p.input.video = video.id;
  const transition = native && process.env.NATIVE_SEARCH === "1";
  if (process.env.ALIAS_UI === "1" || transition) {
    if (transition) p.input.transition = "search";
    const videoPath = "/videos/" + video.id;
    const { associations } = await p.edit(videoPath);
    p.input.person = associations.find((r) => r.kind === "people").recordId;
    p.input.studio = associations.find((r) => r.kind === "studios").recordId;
    if (transition) await observeTransition(p);
    else await nativeAction(p, "start");
    assert.deepEqual((await p.edit(videoPath)).fields.alternativeTitles, ["Anchorage"]);
    assert.deepEqual((await p.edit("/records/people/" + p.input.person)).record.alternativeNames, ["Pilot"]);
    assert.deepEqual((await p.edit("/records/studios/" + p.input.studio)).record.alternativeNames, ["Lighthouse"]);
    assert.equal((await p.edit(meta)).profile.publisherRevision, profile.publisherRevision);
    if (!transition) return;
  } else if (native) await nativeAction(p, "start");
  const status = await p.edit(meta);
  assert.equal(status.profile.id, profile.id);
  assert.equal(status.profile.publisherRevision, profile.publisherRevision);
  assert.equal(status.serverMemberId, caps.memberId);
  assert.notEqual((await s.author.call("capabilities")).memberId, caps.memberId);
  const path = "/videos/" + video.id;
  const detail = () => p.edit(meta + "/records" + path + "?generation=" + status.generation);
  const playback = () => p.play(path);
  await p.play(path + "/feedback", { favorite: true }, "PATCH");
  if (!native) driver(p, "prepare", "prepared");
  if (previewRace) {
    step("enable the real local preview worker after review");
    const before = await p.edit(path);
    assert.equal(before.previewImages.length, 0);
    await p.edit("/processing", { generatePreviews: true }, "PATCH");
    const generated = await wait(async () => {
      const current = await p.edit(path);
      return current.previewImages.some((image) => image.origin === "generated") && current;
    }, 120000);
    assert.equal(generated.revision, before.revision + 1);
    driver(p, "submit", "error", "Changed on server. Review your edits before reloading.");
    assert.equal((await s.author.call("submissions")).items.length, 0);
    step("review again with the completed local preview");
    driver(p, "prepare", "prepared");
  }
  const id = (p.input.submissionId = native
    ? (await s.author.call("submissions?status=pending")).items[0].id
    : driver(p, "submit", "pending").submissionId);
  assert.ok(id);
  assert.equal((await s.author.call("submissions?status=pending")).items.length, 1);
  const submission = await s.author.call("submissions/" + id);
  assert.deepEqual(submission.items.map((i) => i.type).sort(), ["person", "studio", "video"]);
  assert.ok(!JSON.stringify(submission.items).includes("private.mp4"));
  await decide(s, id, "Request changes");
  if (native) await nativeAction(p, "changes");
  else assert.equal(driver(p, "follow", "pending").phase, "awaiting_corrections");
  await correct(s, id, "Web correction");
  await decide(s, id, "Approve");
  if (native) await nativeAction(p, "approved");
  else driver(p, "follow", "approved");
  step("closed Editor playback after server restart");
  await cycle(p);
  assert.equal((await playback()).title, "Web correction");
  assert.equal((await detail()).state, "current");
  assert.equal((await playback()).associations.length, 2);
  assert.equal((await p.play(path + "/feedback")).favorite, true);
  await extended(s, p, status, detail, playback, path);
  await decisions(s, p, detail, playback);
  await disconnect(s, p, playback);
  if (files.length) {
    step("preserved assignment, playback version and original file bytes");
    assert.equal((await p.edit(path)).versions[0].id, files[0].id);
    assert.equal((await p.play(path + "/versions")).length, 1);
    assert.deepEqual(
      await p.edit("/files/" + files[0].id + "/content"),
      readFileSync(resolve(p.folder, "private.mp4")),
    );
  }
  await profileUpdate(s, p, def);
}

// A loopback forwarding port counts only binding status reads by the Mac process.
// The admin checks bypass this port. Neither headers nor payloads are recorded.
async function observeTransition(p) {
  const origin = p.input.server;
  assert.match(origin, /^http:\/\/127\.0\.0\.1:\d+$/);
  let reads = 0;
  const observer = httpServer((req, res) => {
    if (req.method === "GET" && req.url === "/admin/libraries/" + p.id + meta) reads++;
    const upstream = request(origin, { path: req.url, method: req.method, headers: req.headers }, (reply) => {
      res.writeHead(reply.statusCode, reply.headers);
      reply.pipe(res);
    });
    upstream.on("error", () => res.destroy());
    req.pipe(upstream);
  });
  await new Promise((done) => observer.listen(0, loopback, done));
  p.input.server = "http://127.0.0.1:" + observer.address().port;
  try {
    await nativeAction(p, "start");
    assert.ok(reads > 0);
    assert.equal((await p.edit(meta)).ready, true);
    step("binding ready before opening contributions");
    reads = 0;
    try {
      await nativeAction(p, "contribute");
    } finally {
      console.log("Mac binding status GETs after opening contributions", reads);
    }
    assert.ok(reads > 0);
  } finally {
    p.input.server = origin;
    p.observer = observer;
    observer.unref();
  }
}

async function nativeAction(p, action) {
  step("Mac app " + action);
  if (action === "start") {
    const app = spawn(process.env.APP, ["--isolated-fixture"], { stdio: ["ignore", log, log] });
    children.add(app);
    app.once("exit", () => children.delete(app));
    p.app = app;
    await sleep(4500);
  }
  const ax = promisify(execFile)(process.env.AX, [String(p.app.pid), action], { timeout: 100000 });
  ax.child.stdin.end(JSON.stringify(p.input));
  ax.child.stdout.pipe(process.stdout, { end: false });
  await ax;
  if (action === "approved") {
    await stop(p.app);
    p.observer?.close();
  }
}

async function catalog(p) {
  step("Personal library alias search, old writes and concurrency");
  const { edit } = p.local;
  if (!p.features.includes("catalogAliases")) return gap("catalogAliases");
  for (const kind of ["videos", "people", "studios"]) {
    const video = kind === "videos";
    const key = video ? "alternativeTitles" : "alternativeNames";
    const base = video ? "/videos" : "/records/" + kind;
    const body = (aliases) =>
      video
        ? { fields: { title: "Harbor", [key]: aliases }, locked: false }
        : { name: kind === "people" ? "Robin" : "Beacon", [key]: aliases };
    const { id } = await edit(base, body(["Port", "Hafen"]));
    const path = base + "/" + id;
    const read = async () => {
      const row = await edit(path);
      return video ? row : row.record;
    };
    const query = () => edit((video ? "/catalog" : base) + "?q=hafen");
    assert.deepEqual(
      (await query()).items.map((r) => r.id),
      [id],
    );
    await edit(path, body(undefined), "PUT", match(await read()));
    const saved = await read();
    assert.deepEqual((video ? saved.fields : saved)[key], ["Port", "Hafen"]);
    await edit(path, body(["Straße", "STRASSE"]), "PUT", match(saved), 400);
    await edit(path, body(["Dock"]), "PUT", match(saved));
    await edit(path, body([]), "PUT", match(saved), 412);
    assert.equal((await query()).total, 0);
    await edit(path, body(video ? null : []), "PUT", match(await read()));
    const cleared = await read();
    assert.equal((video ? cleared.fields : cleared)[key]?.length ?? 0, 0);
    if (kind === "studios" && p.features.includes("studioLogos")) {
      step("studio upload, replacement, stale deletion and removal");
      const logo = path + "/logo";
      const a = await edit(logo, png(220, 220), "PUT", match(cleared));
      const b = await edit(logo, png(220, 220, 1), "PUT", match(a));
      assert.notEqual(a.logoId, b.logoId);
      assert.deepEqual(await edit("/previews/" + b.logoId), png(220, 220, 1));
      await edit(logo, undefined, "DELETE", match(a), 412);
      assert.equal((await edit(logo, undefined, "DELETE", match(b))).logoId, null);
    }
  }
  assert.equal((await edit(meta)).mode, "personal");
  await studioBatches(edit);
}

// Separate the server's create-by-name contract from the Editor's batch planning.
async function studioBatches(edit) {
  step("two reviewed studio batches, duplicate name and explicit ID retry");
  const name = "Breakwater";
  const bulk = "/videos/bulk";
  const part = async (title) => {
    const { id } = await edit("/videos", { fields: { title }, locked: false });
    const read = () => edit("/videos/" + id);
    const original = await read();
    const body = {
      videoIds: [id],
      expectedRevisions: { [id]: original.revision },
      add: [{ kind: "studios", name }],
    };
    assert.ok((await edit(bulk, { ...body, dryRun: true })).valid);
    return { read, original, body };
  };
  const first = await part("Breakwater I");
  const second = await part("Breakwater II");
  assert.equal((await edit(bulk, first.body, "POST", idem())).changed, 1);
  const [{ recordId }] = (await first.read()).associations;
  assert.ok(recordId);
  assert.equal((await edit(bulk, second.body, "POST", idem(), 409)).code, "duplicate_name");
  const unchanged = await second.read();
  assert.equal(unchanged.revision, second.original.revision);
  assert.deepEqual(unchanged.associations, []);
  const reuse = { ...second.body, add: [{ recordId }] };
  assert.equal((await edit(bulk, reuse, "POST", idem())).changed, 1);
  assert.deepEqual(
    (await second.read()).associations.map((a) => a.recordId),
    [recordId],
  );
  assert.equal((await edit("/records/studios?q=" + name)).total, 1);
}

async function publish(s, items) {
  const { call } = s.admin;
  const result = await call("proposals/validate", { items });
  assert.ok(result.valid);
  const saved = await call("proposals", { items, previewToken: result.previewToken }, "POST", idem());
  assert.equal(saved.outcome, "published");
  return saved.recordIds;
}
async function batch(s, ...items) {
  return (await s.reader.call("records/batch", { items }, "POST", { Prefer: "include-read-proof" })).items;
}
async function update(s, id, changes) {
  const [{ revision, type }] = await batch(s, id);
  await publish(s, [{ action: "edit", ref: id, type, baseRevision: revision, changes }]);
}
async function upload(s, purpose, seed) {
  return (await s.admin.call("images?purpose=" + purpose, png(640, 360, seed), "POST", idem())).id;
}

async function extended(s, p, status, detail, playback, path) {
  step("linked graph and publication by another member");
  const list = async () => (await p.edit(meta + "/records?generation=" + status.generation)).items;
  const links = await list();
  assert.equal(links.length, 3);
  const byKind = (kind) => links.find((l) => l.kind === kind);
  const { remoteId: id } = byKind("videos");
  const person = byKind("people"),
    studio = byKind("studios");
  const personPath = "/records/people/" + person.target;
  const studioPath = "/records/studios/" + studio.target;
  const shared = { studioIds: [studio.remoteId], credits: [{ personId: person.remoteId, role: "Actor" }] };
  const cover = await upload(s, "video", 1);
  await update(s, id, {
    title: "Incoming",
    alternativeTitles: ["Offshore"],
    imageIds: [cover],
    coverImageId: cover,
    credits: [...shared.credits, { personId: person.remoteId, role: "Director" }],
  });
  await cycle(p, false);
  const incoming = await playback();
  assert.equal(incoming.title, "Incoming");
  assert.equal(incoming.associations.filter((x) => x.recordId === person.target).length, 2);
  assert.ok(incoming.primaryPreviewImageId);
  assert.ok((await p.play("/previews/" + incoming.primaryPreviewImageId)).length > 100);
  if (p.features.includes("catalogAliases")) assert.deepEqual(incoming.alternativeTitles, ["Offshore"]);
  step("second linked video sharing the same person and studio");
  const mapping = await publish(s, [
    { action: "create", ref: "new-film", type: "video", document: { title: "Riverside", ...shared } },
  ]);
  const second = await p.edit("/videos", { fields: { title: "Riverside" }, locked: false });
  const secondPath = "/videos/" + second.id;
  await p.edit(
    "/references/" + p.config.plugin + "/links",
    {
      links: [
        {
          kind: "videos",
          target: second.id,
          revision: (await p.edit(secondPath)).revision,
          remoteId: mapping["new-film"],
        },
      ],
    },
    "POST",
    idem(),
  );
  await cycle(p);
  const secondRecord = meta + "/records" + secondPath;
  const review = await p.edit(secondRecord + "?generation=" + status.generation);
  await p.edit(secondRecord + "/resolve", {
    generation: status.generation,
    action: "acceptPublished",
    version: review.version,
    localRevision: review.local.revision,
    changeToken: review.published.changeToken,
  });
  const other = await p.play(secondPath);
  assert.deepEqual(other.associations.map((a) => a.recordId).sort(), [person.target, studio.target].sort());
  step("person and studio refresh without a video edit");
  const caps = await s.reader.call("capabilities");
  const logo = caps.studioLogoArtwork && p.features.includes("studioLogos");
  if (!logo) gap("published studio logos");
  const [original] = await batch(s, id);
  await update(s, person.remoteId, { name: "Rowan", alternativeNames: ["Skipper"] });
  await update(s, studio.remoteId, {
    alternativeNames: ["Lamp"],
    ...(logo && { logoImageId: await upload(s, "logo", 2) }),
  });
  await cycle(p);
  assert.equal((await p.play(personPath)).name, "Rowan");
  if (p.features.includes("catalogAliases")) {
    assert.equal((await p.play("/records/people?search=skipper"))[0].id, person.target);
    assert.equal((await p.play("/records/studios?search=lamp"))[0].id, studio.target);
    assert.equal((await p.play("/videos?search=offshore"))[0].id, p.input.video);
  }
  if (logo) {
    step("studio logo replacement and S3 delivery");
    const readLogo = async () => {
      const local = (await p.play(studioPath)).logoId;
      assert.ok(local);
      const [published] = await batch(s, studio.remoteId);
      const remote = published.document.logoImageId;
      const source = client(s.endpoint, s.reader.credential);
      const bytes = await source("v1/artwork/" + remote);
      assert.ok(bytes.length > 100);
      assert.deepEqual(await p.play("/previews/" + local), bytes);
      return local;
    };
    const before = await readLogo();
    await update(s, studio.remoteId, { logoImageId: await upload(s, "logo", 3) });
    await cycle(p);
    assert.notEqual(await readLogo(), before);
    assert.ok((await listObjects(s.s3, project)).length >= 3);
  }
  assert.equal((await batch(s, id))[0].revision, original.revision);
  assert.equal((await playback()).revision, incoming.revision);
  assert.equal((await p.play(secondPath)).revision, other.revision);
  step("Read-only archive proof and no-proof control after restart");
  await stop(s.host);
  s.host = await s.start();
  const [{ revision, changeToken, readProof }] = await batch(s, id);
  assert.ok(!JSON.stringify(await detail()).includes('"readProof"'));
  const snapshot = { id, revision, changeToken };
  const moderation = async (action) => {
    const response = await s.admin.api.post("/api/web/moderation/records/" + id + "/" + action, {
      headers: s.admin.headers,
      data: { reason: "Acceptance check" },
    });
    assert.ok(response.ok());
  };
  const without = await s.reader.call("records/batch", { items: [id] });
  assert.ok(!("readProof" in without.items[0]));
  const previous = (await detail()).lastSuccessfulAt;
  await moderation("archive");
  await stop(s.host);
  s.host = await s.start();
  const changes = async (items) => (await s.reader.call("records/changes", { items })).items;
  assert.deepEqual(await changes([snapshot]), [{ id, status: "missing" }]);
  const proof = caps.recordReadProof === true;
  if (proof) {
    assert.ok(readProof);
    assert.deepEqual(
      await changes([
        { ...snapshot, readProof },
        { ...snapshot, readProof: "changed" },
      ]),
      [
        { id, status: "archived" },
        { id, status: "missing" },
      ],
    );
  } else gap("recordReadProof");
  await cycle(p);
  const archived = await detail();
  const expected = proof && p.features.includes("metashareAvailability") ? "archived" : "missing";
  assert.equal(archived.state, expected);
  assert.equal((await playback()).title, "Incoming");
  assert.equal(archived.published.document.title, "Incoming");
  if (p.features.includes("metashareAvailability")) {
    assert.ok(previous > 0);
    assert.equal(archived.lastSuccessfulAt, previous);
    assert.equal((await list()).find((r) => r.remoteId === id).lastSuccessfulAt, previous);
  } else gap("metashareAvailability");
  if (proof && expected === "archived") {
    step("key rotation while archived loses proof, preserving history");
    const fresh = await s.reader.api.post("/api/web/account/api-keys", {
      headers: s.reader.headers,
      data: { name: "Rotated", permissions: ["read"] },
    });
    assert.equal(fresh.status(), 201);
    const replacement = await fresh.json();
    await p.api("/admin/metadata-sources/" + p.config.plugin + "/refresh", { apiKey: replacement.secret });
    s.reader.id = replacement.key.id;
    status.generation = (await configure(p.edit, p.config)).generation;
    await cycle(p);
    const missing = await detail();
    assert.equal(missing.state, "missing");
    assert.equal(missing.lastSuccessfulAt, previous);
    assert.equal(missing.published.document.title, "Incoming");
    assert.equal((await playback()).title, "Incoming");
  }
  step("reactivation with the same link");
  await moderation("reactivate");
  await cycle(p);
  assert.equal((await detail()).state, "current");
  assert.equal((await detail()).remoteId, id);
  assert.equal((await playback()).title, "Incoming");
  assert.equal((await p.play(path + "/feedback")).favorite, true);
}

async function decisions(s, p, detail, playback) {
  step("linked proposal and a newer local edit");
  const save = (title) => {
    p.input.title = title;
    driver(p, "edit", "saved");
  };
  save("Proposal");
  driver(p, "prepare", "prepared");
  const submit = () => (p.input.submissionId = driver(p, "submit", "pending").submissionId);
  const id = submit();
  save("Protected");
  await cycle(p);
  assert.equal((await detail()).state, "pending");
  await decide(s, id, "Approve");
  driver(p, "follow", "approved");
  driver(p, "follow", "approved");
  await cycle(p);
  assert.equal((await playback()).title, "Protected");
  const conflict = await detail();
  assert.equal(conflict.base.document.title, "Incoming");
  assert.equal(conflict.published.document.title, "Proposal");
  driver(p, "compare", "conflict");
  driver(p, "accept", "current");
  assert.equal((await playback()).title, "Proposal");
  save("Declined");
  driver(p, "prepare", "prepared");
  step("discard a successful POST response and resume the operation in a fresh Swift process");
  delete p.input.submissionId;
  driver(p, "interrupt", "interrupted");
  const pending = (await s.author.call("submissions?status=pending")).items;
  assert.equal(pending.length, 1);
  p.input.submissionId = driver(p, "follow", "pending").submissionId;
  assert.equal(p.input.submissionId, pending[0].id);
  await decide(s, p.input.submissionId, "Reject");
  driver(p, "follow", "rejected");
  await cycle(p);
  assert.equal((await playback()).title, "Declined");
  driver(p, "compare", "rejected");
  driver(p, "keep", "kept");
  assert.equal((await playback()).title, "Declined");
  assert.equal((await s.author.call("submissions")).items.length, 3);
}

async function disconnect(s, p, playback) {
  step("connection refused, retry and recovery");
  const title = (await playback()).title;
  await stop(s.host);
  await cycle(p, true, "source_unavailable");
  assert.ok((await p.edit(meta)).nextCheck > Date.now() / 1000);
  assert.equal((await playback()).title, title);
  s.host = await s.start();
  await cycle(p);
  step("revoke Read key, pause, reauthorize");
  const keys = "/api/web/account/api-keys";
  const { api, headers, id } = s.reader;
  assert.ok((await api.delete(keys + "/" + id, { headers })).ok());
  await cycle(p, true, "source_authentication");
  assert.equal((await p.edit(meta)).nextCheck, null);
  assert.equal((await playback()).title, title);
  const fresh = await api.post(keys, { headers, data: { name: "Replacement", permissions: ["read"] } });
  assert.equal(fresh.status(), 201);
  await p.api("/admin/metadata-sources/" + p.config.plugin + "/refresh", { apiKey: (await fresh.json()).secret });
  assert.ok((await configure(p.edit, p.config)).ready);
  await cycle(p);
  assert.equal((await playback()).title, title);
  step("switch to Personal and back without resubmitting");
  const count = (await s.author.call("submissions")).items.length;
  assert.equal((await configure(p.edit, { mode: "personal" })).mode, "personal");
  assert.equal((await playback()).title, title);
  assert.ok((await configure(p.edit, p.config)).ready);
  await cycle(p);
  assert.equal((await playback()).title, title);
  assert.equal((await s.author.call("submissions")).items.length, count);
  assert.ok((await s.author.api.delete(keys + "/" + s.author.id, { headers: s.author.headers })).ok());
  await s.author.call("capabilities", undefined, "GET", {}, 401);
  driver(p, "prepare", "error", "invalid_api_key");
  assert.equal((await playback()).title, title);
}

async function profileUpdate(s, p, def) {
  step("publisher update, affected libraries and stale generation");
  const first = await p.edit(meta);
  const second = await configure(p.local.edit, p.config);
  assert.equal(first.profile.revision, second.profile.revision);
  def.labels["videos.customString2"] = "Location";
  const published = await publishProfile(s.admin.api, def, "Film archive", "edit");
  const preview = await p.edit(meta + "/preview", p.config);
  assert.ok(preview.review.affected.find((x) => x.id === p.local.id).willPause);
  assert.equal((await p.edit(meta)).profile.publisherRevision, first.profile.publisherRevision);
  const applied = await p.edit(meta, { ...p.config, confirmation: preview.confirmation }, "PUT");
  assert.equal(applied.profile.publisherRevision, published.publisherRevision);
  assert.equal((await p.local.edit(meta)).error, "profile_changed");
  await p.edit(meta + "/records?generation=" + first.generation, undefined, "GET", {}, 412);
  assert.ok((await configure(p.local.edit, p.config)).ready);
}

async function contexts(first, p) {
  const second = await shareFixture(first);
  mkdirSync("driver");
  step("A20 same-name shares and overlapping remote identities");
  const remoteId = "exvideo000000001";
  const ref = "fixture:common";
  async function seed(s, title) {
    await client(s.url)("/test-host/fixtures/record-ids", { ids: { [ref]: remoteId } });
    const web = async (path, data) => {
      const result = await s.admin.api.post("/api/web/contributions/drafts" + path, {
        data,
        headers: s.admin.headers,
      });
      assert.ok(result.ok());
      return result.json();
    };
    const { id, version } = await web("", {
      items: [{ ref, type: "video", action: "create", document: { title } }],
    });
    const { previewToken } = await web("/" + id + "/preview", { version });
    const created = await web("/" + id + "/submit", { version, previewToken });
    assert.equal(created.recordIds[ref], remoteId);
  }
  await seed(first, "North");
  await seed(second, "South");
  assert.notEqual(
    (await first.reader.call("capabilities")).shareId,
    (await second.reader.call("capabilities")).shareId,
  );
  const { id: plugin } = await p.api("/admin/metadata-sources", {
    name: "Joint",
    endpoint: second.endpoint,
    apiKey: second.reader.credential,
    libraries: [],
  });
  async function bind(s, lib, source) {
    const { id: video } = await lib.edit("/videos", { fields: { title: "Local" }, locked: false });
    const input = {
      ...p.input,
      video,
      library: lib.id,
      plugin: source,
      endpoint: s.endpoint,
      key: s.author.credential,
    };
    driver({ input }, "bind", "bound");
    await lib.edit(
      "/references/" + source + "/links",
      { links: [{ kind: "videos", target: video, revision: 1, remoteId }] },
      "POST",
      idem(),
    );
    return { input, lib };
  }
  const a = await bind(first, p, p.config.plugin);
  const b = await bind(second, p.local, plugin);
  await cycle(p);
  const title = async (x) => (await x.lib.edit("/videos/" + x.input.video)).fields.title;
  for (const [x, expected] of [
    [a, "North"],
    [b, "South"],
  ]) {
    driver(x, "compare", "review");
    driver(x, "accept", "current");
    assert.equal(await title(x), expected);
    x.input.title = expected + " edit";
    driver(x, "edit", "saved");
    driver(x, "prepare", "prepared");
    x.input.submissionId = driver(x, "submit", "pending").submissionId;
  }
  for (const [x, s] of [
    [a, first],
    [b, second],
  ]) {
    const entries = (await s.author.call("submissions")).items;
    assert.deepEqual(
      entries.map((row) => row.id),
      [x.input.submissionId],
    );
  }
  await decide(first, a.input.submissionId, "Approve");
  await decide(second, b.input.submissionId, "Reject");
  driver(b, "follow", "rejected");
  await cycle(p);
  driver(a, "compare", "pending");
  driver(a, "follow", "approved");
  await cycle(p);
  driver(a, "compare", "current");
  driver(b, "compare", "rejected");
  assert.equal((await batch(first, remoteId))[0].document.title, "North edit");
  assert.equal((await batch(second, remoteId))[0].document.title, "South");
  assert.equal(await title(b), "South edit");
}

process.on("SIGTERM", terminate);
process.on("SIGINT", terminate);
try {
  await main();
  console.log("Completed selected checks. Outstanding groups:", gaps.size);
  if (gaps.size) process.exitCode = 2;
} catch (error) {
  const where = error.stack?.match(/joint.mjs:(\d+)/g);
  const reason = /^(HTTP \d+ [a-z_]+|timeout|startup)$/.test(error.message) ? error.message : error.name;
  console.error("FAIL", phase, reason, where);
  process.exitCode = 1;
} finally {
  await Promise.all([...children].map(stop));
  await browser?.close();
}
