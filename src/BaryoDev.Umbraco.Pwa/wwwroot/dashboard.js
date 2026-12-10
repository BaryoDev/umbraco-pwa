// PWA installs dashboard.
//
// Deliberately a custom element with no static imports and no build step. The backoffice already
// ships the uui-* components used here, and a package that needs npm and a bundler to render one
// table is a package that rots the first time the toolchain moves. The tradeoff is no Lit
// templating, which for a single view is not much of a loss.

const API = "/umbraco/management/api/v1/baryodev/pwa";

// Umbraco 17 and 18 call provideContext() on a dashboard as they mount it, which a bare HTMLElement
// does not have, so the mount threw before anything rendered. The mixin comes from the backoffice's
// own import map. Outside the backoffice there is none, and a plain element is enough.
const Base = await import("@umbraco-cms/backoffice/element-api")
  .then(({ UmbElementMixin }) => UmbElementMixin(HTMLElement))
  .catch(() => HTMLElement);

class BaryoDevPwaDashboard extends Base {
  #summary = null;
  #readiness = null;
  #rows = [];
  #weekly = [];
  #weeklyFailed = false;
  #shells = [];
  #shellsFailed = false;
  #funnel = null;
  #funnelFailed = false;
  #offline = null;
  #offlineFailed = false;
  #retention = null;
  #retentionFailed = false;
  #state = "loading"; // loading | ready | error
  #error = "";
  #installedOnly = false;
  #skip = 0;
  #take = 0; // the server's page size, read from each response
  #total = 0;
  #pageError = "";
  #pageRequest = 0;
  #auth = null;
  #manifest = null;

  connectedCallback() {
    super.connectedCallback?.();
    this.#render();
    this.#load();
  }

  async #load() {
    const request = ++this.#pageRequest;
    this.#state = "loading";
    this.#render();

    try {
      const [summary, readiness, page, weekly, shells, funnel, offline, retention] = await Promise.all([
        this.#get(`${API}/summary`),
        this.#get(`${API}/readiness`),
        this.#fetchPage(this.#skip),
        this.#get(`${API}/installs/weekly?weeks=12`).catch(() => null),
        this.#get(`${API}/installs/shells`).catch(() => null),
        this.#get(`${API}/installs/funnel`).catch(() => null),
        this.#get(`${API}/installs/offline`).catch(() => null),
        this.#get(`${API}/installs/retention`).catch(() => null),
      ]);
      if (request !== this.#pageRequest) return;
      this.#retentionFailed = !retention || typeof retention !== "object" || Array.isArray(retention);
      this.#retention = this.#retentionFailed ? null : retention;
      this.#offlineFailed = !offline || typeof offline !== "object" || Array.isArray(offline);
      this.#offline = this.#offlineFailed ? null : offline;
      this.#funnelFailed = !funnel || typeof funnel !== "object" || Array.isArray(funnel);
      this.#funnel = this.#funnelFailed ? null : funnel;
      this.#shellsFailed = !Array.isArray(shells);
      this.#shells = this.#shellsFailed ? [] : shells;
      this.#weeklyFailed = !Array.isArray(weekly);
      this.#weekly = this.#weeklyFailed ? [] : weekly;
      this.#summary = summary;
      this.#readiness = readiness;
      this.#applyPage(page);
      this.#pageError = "";
      this.#state = "ready";
    } catch (err) {
      if (request !== this.#pageRequest) return;
      this.#error = err && err.message ? err.message : "Could not load install data.";
      this.#state = "error";
    }

    this.#render();
  }

  // No take is sent, so the page size is whatever the server defaults to.
  #pageUrl(skip) {
    return `${API}/installs/page?skip=${skip}&installedOnly=${this.#installedOnly}`;
  }

  // If rows were deleted since the last view, the requested page can be empty while the total is
  // not. Step back to the last page that has rows and fetch once more.
  async #fetchPage(skip) {
    const page = await this.#get(this.#pageUrl(skip));
    const items = Array.isArray(page && page.items) ? page.items : [];
    const total = Number(page && page.total) || 0;
    const take = Number(page && page.take) || 0;
    if (!items.length && total > 0 && skip > 0 && take > 0) {
      return this.#get(this.#pageUrl(Math.floor((total - 1) / take) * take));
    }
    return page;
  }

  #applyPage(page) {
    this.#rows = Array.isArray(page && page.items) ? page.items : [];
    this.#total = Number(page && page.total) || 0;
    this.#skip = Number(page && page.skip) || 0;
    this.#take = Number(page && page.take) || this.#rows.length;
  }

  // Reloads the table only, so the stats and the chart stay as they are.
  async #loadPage(skip, focusId) {
    const request = ++this.#pageRequest;
    try {
      const page = await this.#fetchPage(skip);
      if (request !== this.#pageRequest) return;
      this.#applyPage(page);
      this.#pageError = "";
    } catch (err) {
      if (request !== this.#pageRequest) return;
      this.#pageError = err && err.message ? err.message : "Could not load install data.";
    }
    this.#render();

    let target = this.querySelector(`#${focusId}`);
    if (!target || target.hasAttribute("disabled")) {
      target = this.querySelector("#pwa-prev:not([disabled]), #pwa-next:not([disabled])");
    }
    if (target) target.focus();
  }

  async #send(method, url, body) {
    const token = await this.#token();
    const headers = token ? { Authorization: `Bearer ${token}` } : {};
    if (body !== undefined) headers["Content-Type"] = "application/json";
    return fetch(url, {
      method,
      credentials: "same-origin",
      headers,
      body: body === undefined ? undefined : JSON.stringify(body),
    });
  }

  async #get(url) {
    const res = await this.#send("GET", url);

    if (res.status === 401 || res.status === 403) {
      throw new Error("You do not have access to the Settings section.");
    }
    if (!res.ok) {
      throw new Error(`Request failed (${res.status}).`);
    }
    return res.json();
  }

  // The backoffice (Umbraco 14 and later) hands out the signed-in user's token through its auth
  // context. The imports resolve through the backoffice import map; outside it (the preview page)
  // they fail and requests go without a token.
  async #token() {
    this.#auth ??= Promise.all([
      import("@umbraco-cms/backoffice/context-api"),
      import("@umbraco-cms/backoffice/auth"),
    ])
      .then(([{ UmbContextConsumer }, { UMB_AUTH_CONTEXT }]) => {
        // asPromise() only waits; request() is what asks the backoffice for the context.
        const consumer = new UmbContextConsumer(this, UMB_AUTH_CONTEXT);
        const auth = consumer.asPromise();
        consumer.request();
        return auth;
      })
      .catch(() => null);
    const auth = await this.#auth;
    return auth ? auth.getLatestToken() : null;
  }

  #onToggleInstalled = (e) => {
    this.#installedOnly = !!e.target.checked;
    this.#skip = 0;
    this.#load();
  };

  #render() {
    this.innerHTML = `
      <style>
        .pwa-grid { display: grid; gap: var(--uui-size-space-4, 12px); }
        .pwa-stats {
          display: grid; gap: var(--uui-size-space-4, 12px);
          grid-template-columns: repeat(auto-fit, minmax(160px, 1fr));
        }
        .pwa-stat {
          background: var(--uui-color-surface, #fff);
          border: 1px solid var(--uui-color-border, #d8d7d9);
          border-radius: var(--uui-border-radius, 3px);
          padding: var(--uui-size-space-5, 16px);
        }
        .pwa-stat h3 {
          margin: 0 0 4px; font-size: 12px; font-weight: 700;
          letter-spacing: .06em; text-transform: uppercase;
          color: var(--uui-color-text-alt, #68676b);
        }
        .pwa-stat .v { font-size: 30px; font-weight: 300; line-height: 1.1;
                       font-variant-numeric: tabular-nums; }
        .pwa-stat .sub { font-size: 12px; color: var(--uui-color-text-alt, #68676b); }
        .pwa-ready {
          border-radius: var(--uui-border-radius, 3px);
          padding: var(--uui-size-space-4, 12px) var(--uui-size-space-5, 16px);
          border-left: 3px solid;
          font-size: 14px;
        }
        .pwa-ready.ok   { border-color: var(--uui-color-positive, #2b8e57);
                          background: var(--uui-color-positive-standalone, #eaf5ee); }
        .pwa-ready.warn { border-color: var(--uui-color-warning, #fab00f);
                          background: var(--uui-color-warning-standalone, #fdf5e3); }
        .pwa-ready.bad  { border-color: var(--uui-color-danger, #d42054);
                          background: var(--uui-color-danger-standalone, #fbeaef); }
        .pwa-ready ul { margin: 8px 0 0; padding-left: 18px; display: grid; gap: 8px; }
        .pwa-detail { color: var(--uui-color-text-alt, #68676b); font-size: 13px; }
        .pwa-advisory {
          font-size: 10px; text-transform: uppercase; letter-spacing: .06em;
          color: var(--uui-color-text-alt, #68676b);
        }
        .pwa-scroll { overflow-x: auto; }
        table { width: 100%; border-collapse: collapse; font-size: 14px; }
        th {
          text-align: left; padding: 8px 12px 8px 0; white-space: nowrap;
          font-size: 11px; letter-spacing: .06em; text-transform: uppercase;
          color: var(--uui-color-text-alt, #68676b);
          border-bottom: 1px solid var(--uui-color-border, #d8d7d9);
        }
        td {
          padding: 10px 12px 10px 0;
          border-bottom: 1px solid var(--uui-color-divider, #f3f3f5);
          font-variant-numeric: tabular-nums;
        }
        td.mono { font-family: ui-monospace, Menlo, Consolas, monospace; font-size: 12px; }
        .pwa-toolbar { display: flex; align-items: center; gap: 12px; flex-wrap: wrap; }
        .pwa-chart h3 {
          margin: 0 0 8px; font-size: 12px; font-weight: 700;
          letter-spacing: .06em; text-transform: uppercase;
          color: var(--uui-color-text-alt, #68676b);
        }
        .pwa-chart svg { display: block; width: 100%; height: 120px; }
        .pwa-chart .bar { fill: var(--uui-color-interactive, #3544b1); }
        .pwa-chart .base { stroke: var(--uui-color-border, #d8d7d9); stroke-width: 1; }
        .pwa-chart .lbl { fill: var(--uui-color-text-alt, #68676b); font-size: 10px; }
        .pwa-shells h3 {
          margin: 0 0 4px; font-size: 12px; font-weight: 700;
          letter-spacing: .06em; text-transform: uppercase;
          color: var(--uui-color-text-alt, #68676b);
        }
        .pwa-shells p { margin: 2px 0; }
        .pwa-funnel h3 {
          margin: 0 0 8px; font-size: 12px; font-weight: 700;
          letter-spacing: .06em; text-transform: uppercase;
          color: var(--uui-color-text-alt, #68676b);
        }
        .pwa-funnel p { margin: 2px 0; }
        .pwa-funnel-body { display: flex; gap: var(--uui-size-space-6, 24px); flex-wrap: wrap; }
        .pwa-funnel-rows { flex: 1 1 320px; display: grid; gap: 6px; }
        .pwa-funnel-notes { flex: 1 1 260px; }
        .pwa-funnel-row { display: grid; grid-template-columns: 80px 1fr 150px; gap: 8px; align-items: center; font-size: 14px; }
        .pwa-funnel-track { background: var(--uui-color-divider, #f3f3f5); height: 16px; border-radius: 2px; }
        .pwa-funnel-bar { height: 100%; border-radius: 2px; background: var(--uui-color-interactive, #3544b1); }
        .pwa-funnel-bar.accepted { background: var(--uui-color-positive, #2b8e57); }
        .pwa-funnel-bar.dismissed { background: var(--uui-color-danger, #d42054); }
        .pwa-offline h3 {
          margin: 0 0 4px; font-size: 12px; font-weight: 700;
          letter-spacing: .06em; text-transform: uppercase;
          color: var(--uui-color-text-alt, #68676b);
        }
        .pwa-offline p { margin: 2px 0; }
        .pwa-offline-total { font-size: 14px; color: var(--uui-color-text, #1b264f); }
        .pwa-retention h3 {
          margin: 0 0 4px; font-size: 12px; font-weight: 700;
          letter-spacing: .06em; text-transform: uppercase;
          color: var(--uui-color-text-alt, #68676b);
        }
        .pwa-retention p { margin: 2px 0; }
        .pwa-empty { padding: 32px 0; color: var(--uui-color-text-alt, #68676b); max-width: 60ch; }
      </style>

      <uui-box headline="Progressive web app">
        <div class="pwa-grid">${this.#body()}</div>
      </uui-box>
    `;

    const host = this.querySelector(".pwa-manifest-host");
    if (host) {
      // One element for the life of the dashboard, so what an editor typed survives a re-render.
      this.#manifest ??= Object.assign(document.createElement("baryodev-pwa-manifest"), {
        request: (method, url, body) => this.#send(method, url, body),
      });
      host.appendChild(this.#manifest);
    }

    this.#fillShells();
    this.#fillFunnel();
    this.#fillOffline();
    this.#fillRetention();

    const toggle = this.querySelector("#installed-only");
    if (toggle) toggle.addEventListener("change", this.#onToggleInstalled);

    const prev = this.querySelector("#pwa-prev");
    if (prev) {
      prev.addEventListener("click", () => {
        if (this.#skip > 0) this.#loadPage(Math.max(0, this.#skip - this.#take), "pwa-prev");
      });
    }
    const next = this.querySelector("#pwa-next");
    if (next) {
      next.addEventListener("click", () => {
        if (this.#skip + this.#take < this.#total) this.#loadPage(this.#skip + this.#take, "pwa-next");
      });
    }

    const retry = this.querySelector("#retry");
    if (retry) retry.addEventListener("click", () => this.#load());
  }

  #body() {
    if (this.#state === "loading") {
      return `<uui-loader-bar></uui-loader-bar>`;
    }

    if (this.#state === "error") {
      return `
        <div class="pwa-empty">
          <p>${escapeHtml(this.#error)}</p>
          <uui-button id="retry" look="secondary" label="Try again"></uui-button>
        </div>`;
    }

    const s = this.#summary || {};
    const rate = s.totalDevices ? Math.round((s.installed / s.totalDevices) * 100) : 0;
    const platforms = Object.entries(s.byPlatform || {});

    return `
      <div class="pwa-stats">
        ${stat("Installed", s.installed ?? 0, "every browser that ever installed the app; uninstalls cannot be seen")}
        ${stat("Install rate", `${rate}%`, `of ${(s.totalDevices ?? 0).toLocaleString()} seen`)}
        ${stat(
          "Active",
          s.activeLast30Days ?? 0,
          `${(s.activeLast30Days ?? 0).toLocaleString()} of ${(s.installed ?? 0).toLocaleString()} installs seen in the last 30 days`,
        )}
        ${stat(
          "Top platform",
          platforms.length ? platforms[0][0] : "none yet",
          platforms.length ? `${platforms[0][1]} of ${s.installed}` : "no installs recorded",
        )}
      </div>

      <div class="pwa-shells"></div>

      <div class="pwa-funnel"></div>

      <div class="pwa-offline"></div>

      <div class="pwa-retention"></div>

      ${this.#readinessPanel()}

      <div class="pwa-manifest-host"></div>

      ${this.#chart()}

      <div class="pwa-toolbar">
        <uui-toggle id="installed-only" label="Installed only" ${
          this.#installedOnly ? "checked" : ""
        }></uui-toggle>
      </div>

      ${this.#table()}
    `;
  }

  // Which service worker version the installed devices run. Built with textContent only, so a
  // stored value can never become markup. A failed call leaves a note and nothing else.
  #fillShells() {
    const box = this.querySelector(".pwa-shells");
    if (!box || this.#state !== "ready") return;

    const line = (text, cls) => {
      const p = document.createElement("p");
      p.className = `pwa-detail ${cls || ""}`.trim();
      p.textContent = text;
      box.appendChild(p);
    };

    if (this.#shellsFailed) {
      box.classList.add("pwa-shells-unavailable");
      line("Shell versions are unavailable.");
      return;
    }
    if (!this.#shells.length) return;

    const title = document.createElement("h3");
    title.textContent = "Shell versions";
    box.appendChild(title);

    for (const s of this.#shells) {
      const devices = Number(s.devices) || 0;
      if (s.shellVersion == null) {
        line(`${devices} installed ${devices === 1 ? "device has" : "devices have"} not reported a shell version.`, "pwa-shell-unknown");
        continue;
      }
      const pct = Math.round(Number(s.percent) || 0);
      const age = daysAgo(s.activatedAt);
      line(
        `${pct}% of installed devices are on shell ${s.shellVersion}${age ? `, activated ${age}` : ""}`,
        "pwa-shell",
      );
    }
  }

  // The install funnel as four bars with the conversion from each step to the next. Built with
  // textContent only. A failed call leaves a note and nothing else; an off switch leaves one line.
  #fillFunnel() {
    const box = this.querySelector(".pwa-funnel");
    if (!box || this.#state !== "ready") return;

    const el = (tag, text, cls) => {
      const e = document.createElement(tag);
      if (cls) e.className = cls;
      if (text != null) e.textContent = text;
      return e;
    };

    box.appendChild(el("h3", "Install funnel"));

    if (this.#funnelFailed) {
      box.classList.add("pwa-funnel-unavailable");
      box.appendChild(el("p", "The install funnel is unavailable.", "pwa-detail"));
      return;
    }

    const f = this.#funnel;
    if (!f.enabled) {
      box.classList.add("pwa-funnel-off");
      box.appendChild(
        el(
          "p",
          "The install funnel is off. Set BaryoDev:Pwa:TrackInstallFunnel to true in appsettings to record it.",
          "pwa-detail",
        ),
      );
      return;
    }

    const n = (v) => Math.max(0, Number(v) || 0);
    const steps = [
      ["Eligible", n(f.eligible), ""],
      ["Prompted", n(f.prompted), ""],
      ["Dismissed", n(f.dismissed), "dismissed"],
      ["Accepted", n(f.accepted), "accepted"],
    ];
    const max = Math.max(1, ...steps.map((s) => s[1]));
    const pct = (a, b) => (b ? `${Math.round((a / b) * 100)}%` : "n/a");

    const body = el("div", null, "pwa-funnel-body");
    const rows = el("div", null, "pwa-funnel-rows");
    steps.forEach(([label, count, cls], i) => {
      const row = el("div", null, "pwa-funnel-row");
      row.appendChild(el("span", label));
      const track = el("div", null, "pwa-funnel-track");
      const bar = el("div", null, `pwa-funnel-bar ${cls}`.trim());
      bar.style.width = `${(count / max) * 100}%`;
      track.appendChild(bar);
      row.appendChild(track);
      // Dismissed and accepted are both outcomes of a prompt, so both are measured against prompted.
      const from = i === 3 ? steps[1] : steps[i - 1];
      const text = i === 0 ? count.toLocaleString() : `${count.toLocaleString()} (${pct(count, from[1])} of ${from[0].toLowerCase()})`;
      row.appendChild(el("span", text, "pwa-funnel-count"));
      rows.appendChild(row);
    });
    body.appendChild(rows);

    const notes = el("div", null, "pwa-funnel-notes");
    const left = n(f.devicesWithoutPromptApi);
    notes.appendChild(
      el(
        "p",
        `Only browsers that offer an install prompt (Chrome, Edge and other Chromium browsers) are counted. ${left.toLocaleString()} tracked ${left === 1 ? "device has" : "devices have"} no recorded install prompt event and ${left === 1 ? "is" : "are"} left out: every iOS device, other browsers, and devices last seen before the funnel was turned on.`,
        "pwa-detail pwa-funnel-ios",
      ),
    );
    if (f.installedOnly) {
      notes.appendChild(
        el(
          "p",
          "TrackInstalledOnly is on, so devices are not stored before they install. Dismissals cannot be counted and this funnel will undercount them.",
          "pwa-detail pwa-funnel-installed-only",
        ),
      );
    }
    body.appendChild(notes);
    box.appendChild(body);
  }

  // This month's offline launches and cache-served requests, with the split by platform. Built with
  // textContent only. A failed call leaves a note and nothing else; an off switch leaves one line.
  #fillOffline() {
    const box = this.querySelector(".pwa-offline");
    if (!box || this.#state !== "ready") return;

    const el = (tag, text, cls) => {
      const e = document.createElement(tag);
      if (cls) e.className = cls;
      if (text != null) e.textContent = text;
      return e;
    };

    box.appendChild(el("h3", "Offline use"));

    if (this.#offlineFailed) {
      box.classList.add("pwa-offline-unavailable");
      box.appendChild(el("p", "Offline use is unavailable.", "pwa-detail"));
      return;
    }

    const o = this.#offline;
    if (!o.enabled) {
      box.classList.add("pwa-offline-off");
      box.appendChild(
        el(
          "p",
          "Offline use is off. BaryoDev:Pwa:TrackInstalls and BaryoDev:Pwa:TrackOfflineUse must both be true in appsettings to count it.",
          "pwa-detail",
        ),
      );
      return;
    }

    const n = (v) => Math.max(0, Number(v) || 0).toLocaleString();
    const devices = Math.max(0, Number(o.devices) || 0);
    box.appendChild(
      el(
        "p",
        `${n(o.offlineLaunches)} offline launches and ${n(o.cacheServed)} requests served from the cache in ${String(o.month ?? "")}, from ${devices.toLocaleString()} ${devices === 1 ? "device" : "devices"}.`,
        "pwa-offline-total",
      ),
    );

    const platforms = Array.isArray(o.byPlatform) ? o.byPlatform : [];
    for (const p of platforms) {
      box.appendChild(
        el(
          "p",
          `${String(p.platform ?? "other")}: ${n(p.offlineLaunches)} offline launches, ${n(p.cacheServed)} cache-served`,
          "pwa-detail pwa-offline-platform",
        ),
      );
    }
    box.appendChild(
      el("p", "Counted per calendar month (UTC). No URLs or paths are kept.", "pwa-detail"),
    );
  }

  // Day 7 and day 30 retention. Every number carries its window in its own text. Built with
  // textContent only. A failed call leaves a note and nothing else; an off switch leaves one line.
  #fillRetention() {
    const box = this.querySelector(".pwa-retention");
    if (!box || this.#state !== "ready") return;

    const el = (tag, text, cls) => {
      const e = document.createElement(tag);
      if (cls) e.className = cls;
      if (text != null) e.textContent = text;
      return e;
    };

    box.appendChild(el("h3", "Retention"));

    if (this.#retentionFailed) {
      box.classList.add("pwa-retention-unavailable");
      box.appendChild(el("p", "Retention is unavailable.", "pwa-detail"));
      return;
    }

    const r = this.#retention;
    if (!r.enabled) {
      box.classList.add("pwa-retention-off");
      box.appendChild(
        el(
          "p",
          "Retention is off. Set BaryoDev:Pwa:TrackActiveDays to true in appsettings to record it. It also needs BaryoDev:Pwa:TrackInstalls to be true.",
          "pwa-detail",
        ),
      );
      return;
    }

    const n = (v) => Math.max(0, Number(v) || 0);
    const cohort = n(r.cohort);
    box.appendChild(
      el(
        "p",
        `Cohort: ${cohort.toLocaleString()} ${cohort === 1 ? "install" : "installs"} made since active-day tracking was turned on. Earlier installs are not counted.`,
        "pwa-detail pwa-retention-cohort",
      ),
    );

    for (const [key, days] of [["day7", 7], ["day30", 30]]) {
      const d = r[key] || {};
      box.appendChild(
        el(
          "p",
          `Day ${days}: ${n(d.retained).toLocaleString()} of ${n(d.eligible).toLocaleString()} installs opened the app again ${days} or more days after installing. Only installs at least ${days} days old are counted.`,
          `pwa-offline-total pwa-retention-${key}`,
        ),
      );
    }

    const median = r.medianActiveDaysFirst30;
    box.appendChild(
      el(
        "p",
        median == null
          ? "Median days opened in days 1 to 29 after installing: not yet known, no install is 30 days old."
          : `Median days opened in days 1 to 29 after installing: ${Number(median).toLocaleString()}, over installs at least 30 days old.`,
        "pwa-detail pwa-retention-median",
      ),
    );
    box.appendChild(
      el("p", "Uninstalls cannot be seen, so an install that was removed counts as not opening the app.", "pwa-detail"),
    );
  }

  // Browsers enforce installability silently. A site can look completely fine and simply never
  // offer to install, which is exactly what happened on this package's own demo when the
  // manifest icons 404'd. Showing the failing condition turns a mystery into a to-do.
  #readinessPanel() {
    const r = this.#readiness;
    if (!r) return "";

    const failing = (r.checks || []).filter((c) => !c.passed);
    if (!failing.length) {
      return `<div class="pwa-ready ok">
        <strong>This site is installable.</strong>
        Visitors on Android and desktop Chrome will be offered the install prompt.
      </div>`;
    }

    const blocking = failing.filter((c) => !c.advisory);
    const rows = failing
      .map(
        (c) => `<li><strong>${escapeHtml(c.name)}</strong>${
          c.advisory ? ' <span class="pwa-advisory">advisory</span>' : ""
        }<br><span class="pwa-detail">${escapeHtml(c.detail)}</span></li>`,
      )
      .join("");

    return `<div class="pwa-ready ${blocking.length ? "bad" : "warn"}">
      <strong>${
        blocking.length
          ? "This site is not installable yet."
          : "Installable, with one recommendation."
      }</strong>
      <ul>${rows}</ul>
    </div>`;
  }

  // Weekly installs as inline SVG bars. Colours come from --uui-* tokens so it follows the theme,
  // and the aria-label carries the same numbers for screen readers.
  #chart() {
    const weeks = this.#weekly.map((w) => ({
      start: String(w.weekStart ?? "").slice(0, 10),
      count: Math.max(0, Number(w.count) || 0),
    }));
    const total = weeks.reduce((sum, w) => sum + w.count, 0);

    if (this.#weeklyFailed) {
      return `<div class="pwa-chart pwa-chart-unavailable">
        <h3>Installs per week</h3>
        <p class="pwa-detail">Weekly installs are unavailable.</p>
      </div>`;
    }

    if (!weeks.length || total === 0) {
      return `<div class="pwa-chart pwa-chart-empty">
        <h3>Installs per week</h3>
        <p class="pwa-detail">No installs in the last ${weeks.length || 12} weeks.</p>
      </div>`;
    }

    const max = Math.max(...weeks.map((w) => w.count));
    const slot = 100 / weeks.length;
    const bars = weeks
      .map((w, i) => {
        const h = w.count ? Math.max(2, (w.count / max) * 90) : 0;
        const label = `Week of ${w.start}: ${w.count} installs`;
        return `<rect class="bar" x="${(i * slot + slot * 0.15).toFixed(2)}" y="${(100 - h).toFixed(2)}"
          width="${(slot * 0.7).toFixed(2)}" height="${h.toFixed(2)}"><title>${escapeHtml(label)}</title></rect>`;
      })
      .join("");
    const summary = `Installs per week, ${total} in total. ${weeks
      .map((w) => `Week of ${w.start}: ${w.count}`)
      .join(". ")}.`;

    return `<div class="pwa-chart">
      <h3>Installs per week</h3>
      <svg viewBox="0 0 100 100" preserveAspectRatio="none" role="img" aria-label="${escapeHtml(summary)}">
        ${bars}
        <line class="base" x1="0" y1="100" x2="100" y2="100" vector-effect="non-scaling-stroke"></line>
      </svg>
    </div>`;
  }

  #pager() {
    const from = this.#total ? this.#skip + 1 : 0;
    const to = this.#skip + this.#rows.length;
    const atStart = this.#skip <= 0;
    const atEnd = this.#skip + this.#take >= this.#total;
    return `
      <div class="pwa-toolbar pwa-pager">
        <uui-button id="pwa-prev" look="secondary" label="Previous page"
          aria-label="Previous page" ${atStart ? "disabled" : ""}>Previous</uui-button>
        <uui-button id="pwa-next" look="secondary" label="Next page"
          aria-label="Next page" ${atEnd ? "disabled" : ""}>Next</uui-button>
        <span class="pwa-detail" id="pwa-range">Showing ${from} to ${to} of ${this.#total}</span>
      </div>`;
  }

  #table() {
    if (this.#pageError) {
      return `
        <div class="pwa-empty pwa-page-error">
          <p>${escapeHtml(this.#pageError)}</p>
          <uui-button id="retry" look="secondary" label="Try again"></uui-button>
        </div>`;
    }

    if (!this.#rows.length && this.#total === 0) {
      return `
        <div class="pwa-empty">
          <p><strong>Nothing recorded yet.</strong></p>
          <p>Add <code>&lt;script src="/baryodev-pwa.js" defer&gt;&lt;/script&gt;</code> and
          <code>&lt;link rel="manifest" href="/manifest.webmanifest"&gt;</code> to your site
          layout, then load a page on the front end. Reports arrive on the next launch.</p>
        </div>`;
    }

    const rows = this.#rows
      .map(
        (r) => `
        <tr>
          <td class="mono">${escapeHtml(shortId(r.deviceId))}</td>
          <td>${escapeHtml(r.platform || "other")}</td>
          <td>${
            r.installed
              ? `<uui-tag color="positive" look="secondary">installed</uui-tag>`
              : `<uui-tag look="secondary">browser</uui-tag>`
          }</td>
          <td>${escapeHtml(r.displayMode)}</td>
          <td>${Number(r.launchCount || 0).toLocaleString()}</td>
          <td>${formatDate(r.installedAt)}</td>
          <td>${formatDate(r.lastSeenAt)}</td>
        </tr>`,
      )
      .join("");

    return `
      <div class="pwa-scroll">
        <table>
          <thead>
            <tr>
              <th>Device</th><th>Platform</th><th>State</th><th>Last mode</th>
              <th>Launches</th><th>Installed</th><th>Last seen</th>
            </tr>
          </thead>
          <tbody>${rows}</tbody>
        </table>
      </div>
      ${this.#pager()}`;
  }
}

// The manifest section. It takes its request function from the dashboard, so the bearer token and
// the 401 handling exist once. Typed values are properties set after render and read back as
// properties, never markup; every server string reaches innerHTML through escapeHtml.
const MANIFEST_FIELDS = [
  ["name", "Name", "input"],
  ["shortName", "Short name", "input"],
  ["startUrl", "Start URL", "input"],
  ["description", "Description", "textarea"],
  ["display", "Display", "select"],
  ["orientation", "Orientation", "select"],
  ["themeColor", "Theme colour", "color"],
  ["backgroundColor", "Background colour", "color"],
];
const DISPLAYS = ["standalone", "minimal-ui", "fullscreen", "browser"];
const ORIENTATIONS = [
  "any", "natural", "landscape", "portrait",
  "portrait-primary", "portrait-secondary", "landscape-primary", "landscape-secondary",
];

const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

const asObject = (v) => (v && typeof v === "object" && !Array.isArray(v) ? v : {});
const asText = (v) => (typeof v === "string" ? v : "");

class BaryoDevPwaManifest extends HTMLElement {
  request = null;
  #started = false;
  #state = "loading"; // loading | ready | error
  #error = "";
  #revision = 0;
  #config = {};
  #draft = {};
  #fieldErrors = {};
  #offline = { key: "", name: "", url: "", resolved: false };
  #offlineDraft = "";
  #summary = [];
  #failure = "";
  #notice = "";
  #warnings = [];
  #busy = false;
  #confirming = false;
  #top = null;
  #status = null;
  #rest = null;

  connectedCallback() {
    if (this.#started) return;
    this.#started = true;
    this.#render();
    this.#load();
  }

  async #fetch(method, body) {
    try {
      return await this.request(method, `${API}/settings`, body);
    } catch {
      return null;
    }
  }

  // Throws a message fit to show. Used for the first load and for the reload after a save.
  async #read() {
    const res = await this.#fetch("GET");
    if (!res) throw new Error("Could not reach the server.");
    if (res.status === 401 || res.status === 403) {
      throw new Error("You do not have access to the Settings section.");
    }
    if (!res.ok) throw new Error(`Request failed (${res.status}).`);

    const view = await res.json().catch(() => null);
    if (!view || typeof view !== "object" || Array.isArray(view)) {
      throw new Error("The server sent a response that could not be read.");
    }
    const stored = asObject(view.stored);
    this.#revision = Number(view.revision) || 0;
    this.#config = asObject(view.config);
    this.#draft = {};
    for (const [key] of MANIFEST_FIELDS) this.#draft[key] = asText(stored[key]);
    const page = asObject(view.offlinePage);
    this.#offline = {
      key: asText(page.documentKey),
      name: asText(page.name),
      url: asText(page.url),
      resolved: page.resolved === true,
    };
    this.#offlineDraft = this.#offline.key;
  }

  async #load() {
    this.#state = "loading";
    this.#render();
    try {
      await this.#read();
      this.#state = "ready";
    } catch (err) {
      this.#error = err.message;
      this.#state = "error";
    }
    this.#render();
  }

  #control(key) {
    return this.querySelector(`#pwa-m-${key}`);
  }

  #capture() {
    for (const [key] of MANIFEST_FIELDS) {
      const el = this.#control(key);
      if (el) this.#draft[key] = asText(el.value);
    }
    const picker = this.#control("offlinePage");
    if (picker) this.#offlineDraft = asText(picker.value).split(",")[0].trim();
  }

  // Runs one request with every button disabled, and puts the page back whatever happens.
  async #run(work, restore) {
    if (this.#busy) return;
    this.#capture();
    this.#busy = true;
    this.#failure = "";
    this.#notice = "";
    this.#summary = [];
    this.#fieldErrors = {};
    this.#warnings = [];
    this.#confirming = false;
    this.#render();
    try {
      await work();
    } finally {
      this.#busy = false;
      this.#render();
      (this.querySelector(".pwa-m-alert") ?? this.querySelector(restore))?.focus();
    }
  }

  // The reload after a save, a reset or a conflict. A failure here must not look like a failed save.
  async #reload(prefix) {
    try {
      await this.#read();
    } catch (err) {
      this.#failure = `${prefix} but the form could not be refreshed: ${err.message}`;
    }
  }

  #fail(res, what) {
    if (!res) return `Could not reach the server, so ${what} did not happen. Nothing you typed was lost.`;
    if (res.status === 401 || res.status === 403) {
      return "You do not have access to the Settings section. Nothing you typed was lost.";
    }
    return `Could not ${what} (${res.status}). Nothing you typed was lost.`;
  }

  #save() {
    return this.#run(async () => {
      const manifest = {};
      for (const [key] of MANIFEST_FIELDS) {
        const v = this.#draft[key];
        manifest[key] = v.trim() ? v : null;
      }

      // Sent only when it changed, so a save of other fields never re-checks a page nobody touched.
      const body = { revision: this.#revision, manifest };
      if (this.#offlineDraft !== this.#offline.key) {
        if (this.#offlineDraft && !GUID.test(this.#offlineDraft)) {
          this.#fieldErrors.offlinePage = "Enter the key of a page, such as 3f2504e0-4f89-11d3-9a0c-0305e82c3301.";
          this.#failure = "Not saved. One field needs correcting.";
          return;
        }
        body.offlinePage = { documentKey: this.#offlineDraft || null };
      }

      const res = await this.#fetch("PUT", body);
      if (res && res.status === 200) {
        const body = asObject(await res.json().catch(() => null));
        this.#warnings = Array.isArray(body.warnings) ? body.warnings.map(String) : [];
        this.#notice = "Saved.";
        await this.#reload("Saved,");
      } else if (res && res.status === 400) {
        const body = asObject(await res.json().catch(() => null));
        const errors = Array.isArray(body.errors) ? body.errors : [];
        let count = 0;
        for (const e of errors) {
          const field = asText(asObject(e).field);
          const message = asText(asObject(e).message);
          if (!message.trim()) continue;
          count++;
          if (field === "offlinePage" || MANIFEST_FIELDS.some(([key]) => key === field)) this.#fieldErrors[field] = message;
          else this.#summary.push(message);
        }
        this.#failure = count
          ? `Not saved. ${count === 1 ? "One field needs" : `${count} fields need`} correcting.`
          : asText(body.detail) || asText(body.title) || "Not saved (400)";
      } else if (res && res.status === 409) {
        await this.#reload("Someone else saved first,");
        this.#failure ||=
          "Someone else saved first, so nothing was saved. The stored values are shown again. Review them, then make your change again.";
      } else if (res && res.status === 503) {
        const body = asObject(await res.json().catch(() => null));
        this.#failure = asText(body.detail) || asText(body.title) || this.#fail(res, "save");
      } else {
        this.#failure = this.#fail(res, "save");
      }
    }, "#pwa-m-save");
  }

  #reset() {
    return this.#run(async () => {
      const res = await this.#fetch("DELETE");
      if (res && res.ok) {
        this.#notice = "Reset. The manifest uses appsettings again.";
        await this.#reload("Reset,");
      } else {
        this.#failure = this.#fail(res, "reset");
      }
    }, "#pwa-m-reset");
  }

  #ask(confirming) {
    if (this.#busy) return;
    this.#capture();
    this.#confirming = confirming;
    this.#render();
    this.querySelector(confirming ? "#pwa-m-reset-yes" : "#pwa-m-reset")?.focus();
  }

  // The tag, the "use appsettings" control and the swatch follow what is in the field now.
  #mark(key) {
    const el = this.#control(key);
    const box = this.querySelector(`[data-field="${key}"]`);
    if (!el || !box) return;
    const value = asText(el.value);
    const edited = value.trim() !== "";
    this.#draft[key] = value;
    box.querySelector(".pwa-m-tag").textContent = edited ? "edited" : "from appsettings";
    box.querySelector(".pwa-m-tag").setAttribute("color", edited ? "warning" : "default");
    box.querySelector(".pwa-m-use").style.display = edited ? "" : "none";
    const swatch = box.querySelector(".pwa-m-swatch");
    if (swatch) {
      const shown = edited ? value.trim() : asText(this.#config[key]);
      swatch.style.background = shown && CSS.supports("color", shown) ? shown : "transparent";
    }
  }

  #field([key, label, kind]) {
    const config = asText(this.#config[key]);
    const error = this.#fieldErrors[key];
    const id = `pwa-m-${key}`;
    const placeholder = escapeHtml(config);
    let control;
    if (kind === "textarea") {
      control = `<uui-textarea id="${id}" label="${label}" placeholder="${placeholder}"></uui-textarea>`;
    } else if (kind === "select") {
      control = `<uui-select id="${id}" label="${label}"></uui-select>`;
    } else {
      control = `<uui-input id="${id}" label="${label}" placeholder="${placeholder}"></uui-input>`;
    }
    const swatch = kind === "color" ? `<span class="pwa-m-swatch" aria-hidden="true"></span>` : "";
    return `
      <div class="pwa-m-field" data-field="${key}">
        <div class="pwa-m-head">
          <label for="${id}">${label}</label>
          <uui-tag class="pwa-m-tag" look="secondary"></uui-tag>
          <uui-button class="pwa-m-use" look="secondary" compact label="Use appsettings for ${label}"
            ${this.#busy ? "disabled" : ""}>Use appsettings</uui-button>
        </div>
        <div class="pwa-m-control">${control}${swatch}</div>
        ${error ? `<div class="pwa-m-error" id="${id}-error">${escapeHtml(error)}</div>` : ""}
      </div>`;
  }

  // The backoffice's own document picker when it has been loaded, and a plain key field when it has
  // not. The picker is only defined once something in the backoffice has used it.
  #offlineField() {
    const error = this.#fieldErrors.offlinePage;
    const id = "pwa-m-offlinePage";
    const picker = customElements.get("umb-input-document") !== undefined;
    const control = picker
      ? `<umb-input-document id="${id}" max="1"></umb-input-document>`
      : `<uui-input id="${id}" label="Offline page key" placeholder="Key of a published page"></uui-input>`;
    const hint = picker
      ? ""
      : `<div class="pwa-m-hint">Paste the key of a published page that anyone can open. It is on the page's Info tab.</div>`;

    let info;
    if (!this.#offline.key) {
      info = "The default offline page is in use.";
    } else if (this.#offline.resolved) {
      info = `Offline visitors see ${escapeHtml(this.#offline.name)} (${escapeHtml(this.#offline.url)}).`;
    } else {
      info = "The chosen page is not published, is protected or no longer exists, so the default offline page is in use.";
    }

    return `
      <div class="pwa-m-field" data-offline>
        <div class="pwa-m-head">
          <label id="${id}-label" for="${id}">Offline page</label>
          <uui-button class="pwa-m-offline-clear" look="secondary" compact label="Use the default offline page"
            ${this.#busy ? "disabled" : ""}>Use the default offline page</uui-button>
        </div>
        <div class="pwa-m-control"${picker ? ` role="group" aria-labelledby="${id}-label"` : ""}>${control}</div>
        ${hint}
        <div class="pwa-m-offline-info">${info}</div>
        ${error ? `<div class="pwa-m-error" id="${id}-error">${escapeHtml(error)}</div>` : ""}
      </div>`;
  }

  #fillOffline() {
    const el = this.#control("offlinePage");
    if (!el) return;
    const clear = this.querySelector(".pwa-m-offline-clear");
    const show = () => {
      this.#offlineDraft = asText(el.value).split(",")[0].trim();
      clear.style.display = this.#offlineDraft ? "" : "none";
    };

    if (el.localName === "umb-input-document") {
      el.max = 1;
      el.value = this.#offlineDraft;
      el.readonly = this.#busy;
    } else {
      el.value = this.#offlineDraft;
      el.disabled = this.#busy;
    }
    this.#announce(el, "offlinePage");
    for (const type of ["input", "change"]) el.addEventListener(type, show);
    show();

    clear.addEventListener("click", () => {
      if (this.#busy) return;
      el.value = "";
      show();
    });
  }

  // aria-describedby cannot cross a shadow root, so a reachable inner control gets the message as
  // its description; otherwise the host carries the reference to the visible message.
  async #announce(el, key) {
    const message = this.#fieldErrors[key];
    if (!message) return;
    try {
      await el.updateComplete;
    } catch {
      // fall through to whatever is reachable
    }
    const inner = el.shadowRoot?.querySelector("input, textarea, select");
    if (inner) {
      inner.setAttribute("aria-invalid", "true");
      inner.setAttribute("aria-description", message);
    } else {
      el.setAttribute("aria-invalid", "true");
      el.setAttribute("aria-describedby", `pwa-m-${key}-error`);
    }
  }

  #fillControls() {
    for (const field of MANIFEST_FIELDS) {
      const [key, , kind] = field;
      const el = this.#control(key);
      if (!el) continue;
      if (kind === "select") {
        const values = key === "display" ? DISPLAYS : ORIENTATIONS;
        const config = asText(this.#config[key]);
        el.options = [
          { name: config ? `Use appsettings (${config})` : "Use appsettings", value: "", selected: !this.#draft[key] },
          ...values.map((v) => ({ name: v, value: v, selected: this.#draft[key] === v })),
        ];
      }
      el.value = this.#draft[key] ?? "";
      el.disabled = this.#busy;
      this.#announce(el, key);
      for (const type of ["input", "change"]) el.addEventListener(type, () => this.#mark(key));
      this.#mark(key);

      this.querySelector(`[data-field="${key}"] .pwa-m-use`).addEventListener("click", () => {
        if (this.#busy) return;
        el.value = "";
        this.#mark(key);
      });
    }
  }

  // The frame is built once so the status node survives every render and its text changes are announced.
  #frame() {
    if (this.#top) return;
    const style = `<style>
      .pwa-m-section { margin-top: var(--uui-size-space-2, 6px); }
      .pwa-m-fields { display: grid; gap: var(--uui-size-space-4, 12px); max-width: 640px; }
      .pwa-m-head { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; margin-bottom: 4px; }
      .pwa-m-head label { font-weight: 700; }
      .pwa-m-control { display: flex; align-items: center; gap: 8px; }
      .pwa-m-control > uui-input, .pwa-m-control > uui-textarea, .pwa-m-control > uui-select,
      .pwa-m-control > umb-input-document { flex: 1; }
      .pwa-m-offline-info { font-size: 13px; margin-top: 4px; }
      .pwa-m-swatch { width: 24px; height: 24px; flex: none; border-radius: 3px;
        border: 1px solid var(--uui-color-border, #d8d7d9); }
      .pwa-m-error { color: var(--uui-color-danger, #d42054); font-size: 13px; margin-top: 4px; }
      .pwa-m-alert { color: var(--uui-color-danger, #d42054); margin-bottom: 12px; }
      .pwa-m-warnings { margin: 8px 0 12px; padding-left: 18px; }
      .pwa-m-actions { display: flex; align-items: center; gap: 8px; flex-wrap: wrap;
        margin-top: var(--uui-size-space-5, 16px); }
    </style>`;
    this.innerHTML = `${style}<div class="pwa-m-section"><uui-box headline="Manifest">
      <div class="pwa-m-top"></div><div role="status"></div><div class="pwa-m-rest"></div>
    </uui-box></div>`;
    this.#top = this.querySelector(".pwa-m-top");
    this.#status = this.querySelector("[role=status]");
    this.#rest = this.querySelector(".pwa-m-rest");
  }

  #render() {
    this.#frame();
    let top = "";
    let rest = "";
    if (this.#state === "loading") {
      top = `<uui-loader-bar></uui-loader-bar>`;
    } else if (this.#state === "error") {
      top = `<p class="pwa-m-error">${escapeHtml(this.#error)}</p>
        <uui-button id="pwa-m-retry" look="secondary" label="Try again">Try again</uui-button>`;
    } else {
      const alert = this.#failure || this.#summary.length
        ? `<div class="pwa-m-alert" role="alert" tabindex="-1">${escapeHtml(this.#failure)}${
            this.#summary.length
              ? `<ul>${this.#summary.map((m) => `<li>${escapeHtml(m)}</li>`).join("")}</ul>`
              : ""
          }</div>`
        : "";
      const warnings = this.#warnings.length
        ? `<ul class="pwa-m-warnings" aria-label="Warnings">${this.#warnings
            .map((w) => `<li>${escapeHtml(w)}</li>`)
            .join("")}</ul>`
        : "";
      const disabled = this.#busy ? "disabled" : "";
      const reset = this.#confirming
        ? `<span class="pwa-m-confirm" role="group" aria-label="Confirm reset">
            Clear every saved field and use appsettings again?
            <uui-button id="pwa-m-reset-yes" look="primary" color="danger" label="Yes, reset all" ${disabled}>Yes, reset all</uui-button>
            <uui-button id="pwa-m-reset-no" look="secondary" label="Cancel" ${disabled}>Cancel</uui-button>
          </span>`
        : `<uui-button id="pwa-m-reset" look="secondary" label="Reset all to appsettings" ${disabled}>Reset all to appsettings</uui-button>`;
      top = `
        <p class="pwa-m-hint">Fields you fill in here replace the appsettings value. Fields left blank keep using appsettings.</p>
        ${alert}`;
      rest = `
        ${warnings}
        <div class="pwa-m-fields">${MANIFEST_FIELDS.map((f) => this.#field(f)).join("")}${this.#offlineField()}</div>
        <div class="pwa-m-actions">
          <uui-button id="pwa-m-save" look="primary" color="positive" label="Save manifest" ${disabled}>Save</uui-button>
          ${reset}
        </div>`;
    }

    this.#top.innerHTML = top;
    this.#rest.innerHTML = rest;
    this.#status.textContent = this.#state === "ready" ? this.#notice : "";

    this.querySelector("#pwa-m-retry")?.addEventListener("click", () => this.#load());
    if (this.#state !== "ready") return;

    this.#fillControls();
    this.#fillOffline();
    this.querySelector("#pwa-m-save").addEventListener("click", () => this.#save());
    this.querySelector("#pwa-m-reset")?.addEventListener("click", () => this.#ask(true));
    this.querySelector("#pwa-m-reset-no")?.addEventListener("click", () => this.#ask(false));
    this.querySelector("#pwa-m-reset-yes")?.addEventListener("click", () => this.#reset());
  }
}

function stat(label, value, sub) {
  return `
    <div class="pwa-stat">
      <h3>${escapeHtml(label)}</h3>
      <div class="v">${escapeHtml(String(value))}</div>
      <div class="sub">${escapeHtml(sub)}</div>
    </div>`;
}

// The device id is generated by the visitor's browser, so it is not sensitive, but showing it in
// full invites treating it as an identity. A prefix is enough to tell two rows apart.
function shortId(id) {
  return id && id.length > 12 ? `${id.slice(0, 12)}...` : id || "";
}

function daysAgo(value) {
  if (!value) return "";
  const t = new Date(value).getTime();
  if (Number.isNaN(t)) return "";
  const days = Math.max(0, Math.floor((Date.now() - t) / 86400000));
  if (days === 0) return "today";
  return days === 1 ? "1 day ago" : `${days} days ago`;
}

function formatDate(value) {
  if (!value) return "&mdash;";
  const d = new Date(value);
  return Number.isNaN(d.getTime()) ? "&mdash;" : d.toLocaleDateString();
}

// Every value interpolated into the markup above goes through this, without exception.
// It matters more here than it looks: `deviceId` and `platform` arrive from an anonymous public
// endpoint, are stored, and are then rendered inside a signed-in administrator's browser. That is
// a stored-XSS path if anything reaches innerHTML raw. The server truncates and whitelists on the
// way in; this is the second half of the same job.
function escapeHtml(value) {
  return String(value ?? "").replace(
    /[&<>"']/g,
    (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c],
  );
}

customElements.define("baryodev-pwa-manifest", BaryoDevPwaManifest);
customElements.define("baryodev-pwa-dashboard", BaryoDevPwaDashboard);
export default BaryoDevPwaDashboard;
