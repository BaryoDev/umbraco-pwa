# Changelog

Notable changes to `BaryoDev.Umbraco.Pwa`. Follows [Keep a Changelog](https://keepachangelog.com)
and [semantic versioning](https://semver.org).

Additions to the public surface are a minor. Anything removed or changed in place is a major, and
gets a migration note here.

There are five public surfaces, not one: the assembly API, the configuration keys, the report
contract, the database table and the generated asset URLs. [VERSIONING.md](VERSIONING.md) says what
each covers and which test gates it.

## [Unreleased]

### Added

- The manifest can be edited in the backoffice. The PWA dashboard has a settings view for name, short name, description, colours, display, orientation and start URL. Stored values are kept in the database and laid over configuration with no restart, and a second server picks a change up. A save that would break a readiness check is refused, and a stale save answers 409. The API is `GET`, `PUT` and `DELETE /umbraco/management/api/v1/baryodev/pwa/settings` ([#6](https://github.com/BaryoDev/umbraco-pwa/issues/6))
- `Manifest:Orientation`, unset by default ([#6](https://github.com/BaryoDev/umbraco-pwa/issues/6))
- The offline page can be an Umbraco content node, chosen in the dashboard. The worker precaches the page and its same-origin assets at install, bypassing the HTTP cache. A page that is unpublished, trashed, protected or served on a hostname of its own stops being used and the configured `NavigationFallback` applies again. A response that redirects away from the page is not cached, and a worker drops the entry of a page that is no longer the fallback. Publishing the page, or changing its domains or languages, gives installed apps a new worker ([#7](https://github.com/BaryoDev/umbraco-pwa/issues/7), [#244](https://github.com/BaryoDev/umbraco-pwa/issues/244))
- `Manifest:ShareTarget` declares a share target (`Action`, `Method`, `Params`, `Files`), with an advisory readiness check. The package has no receiving endpoint: `Action` is a page of the site ([#12](https://github.com/BaryoDev/umbraco-pwa/issues/12))
- Opt-in content sync. With `ServiceWorker:ContentSync:Enabled` on, an installed app in a browser that grants periodic background sync fetches pages published since its last visit, so they open offline. `GET /umbraco/pwa/api/changes?since=` lists them, limited by `MaxPages` and `MaxRequestsPerMinute`. Pages are fetched without credentials, at most 1 MB each and 4 MB per run. `MinIntervalHours` sets the interval asked for. It is off by default, and with it off the worker is unchanged ([#27](https://github.com/BaryoDev/umbraco-pwa/issues/27))
- The install icons can come from one media image, set through the settings API (`icons.mediaKey`). The 192 and 512 pixel PNGs and a 180 pixel `apple-touch-icon` are made by Umbraco's own image pipeline, so no image library is added. Maskable icons in configuration are kept after them. Media that is gone, trashed or not an image leaves the configured icons in place ([#8](https://github.com/BaryoDev/umbraco-pwa/issues/8))
- Opt-in forms sync for single-step forms. With `FormSync:Enabled` on and a form listed in `FormSync:FormIds`, a submit made with no connection is saved on the device and sent later by background sync, or by the page where the browser has none. The site supplies an `IPwaFormSubmissionHandler`; until it does, `POST /umbraco/pwa/api/forms-sync` answers 501. Each submission carries a one-use token from `GET /umbraco/pwa/api/forms-sync/token`, and the server claims its key before calling the handler, so a submission reaches the handler at most once per token. A failed item keeps its values and fills the form in again. Password, card, one-time code and file fields are never stored. Off by default, with an advisory readiness check ([#26](https://github.com/BaryoDev/umbraco-pwa/issues/26))
- The README has a recipe for an install page ([#110](https://github.com/BaryoDev/umbraco-pwa/issues/110))

### Changed

- The client script unregisters the content sync tag when content sync is off, so a site that turns it off stops syncing. This adds a few lines to the script for every site ([#27](https://github.com/BaryoDev/umbraco-pwa/issues/27))

### Fixed

- An install report no longer counts as an app launch ([#231](https://github.com/BaryoDev/umbraco-pwa/issues/231))

### Security

- `System.Security.Cryptography.Xml` and `System.Security.Cryptography.Pkcs` are pinned to 10.0.16, and on net10.0 `Microsoft.Bcl.Cryptography` and `Microsoft.Extensions.Identity.Core` too, to clear advisories on versions Umbraco brings in ([#241](https://github.com/BaryoDev/umbraco-pwa/issues/241))

## [0.8.0] - 2026-12-08

### Added

- An optional notice tells visitors that a new version of the site is ready, with Reload and Dismiss buttons. It is off by default: set `UpdateNotice:Enabled` to `true` to turn it on, and set `Message`, `ButtonText` and `DismissText` if the site is not in English. It never reloads the page on its own ([#11](https://github.com/BaryoDev/umbraco-pwa/issues/11))
- `IPwaInstallService.GetPageAsync` and `GET /umbraco/management/api/v1/baryodev/pwa/installs/page?skip=&take=&installedOnly=` return one page of tracked devices plus the total. `take` defaults to 50 and is clamped to 1 to 500. The interface member has a default body, so your own implementations of `IPwaInstallService` keep compiling. The dashboard still loads the full list; its page control is a follow-up ([#35](https://github.com/BaryoDev/umbraco-pwa/issues/35))
- An optional offline notice tells a visitor already on a page that the connection has gone, and removes itself when it returns. It is off by default: set `OfflineNotice:Enabled` to `true`, and set `Message` and `DismissText` to change its text. It shares the update notice's look and `HideOnPaths`, and the two stack instead of overlapping ([#111](https://github.com/BaryoDev/umbraco-pwa/issues/111))
- `Manifest:Screenshots` declares manifest screenshots (`Src`, `Sizes`, `Type`, `FormFactor`, `Label`), so Chrome can show its richer install dialogue. A new advisory readiness check, "Install screenshots", says when mobile (no `narrow` screenshot) or desktop (no `wide` one) will get the plain prompt. It never blocks ([#9](https://github.com/BaryoDev/umbraco-pwa/issues/9))
- The dashboard shows installs per week for the last 12 weeks above the device table, from `IPwaInstallService.GetWeeklyInstallsAsync` and `GET /umbraco/management/api/v1/baryodev/pwa/installs/weekly?weeks=` (1 to 52, default 12). Weeks start Monday 00:00 UTC. If the call fails, the rest of the dashboard still loads ([#3](https://github.com/BaryoDev/umbraco-pwa/issues/3))
- `Manifest:Shortcuts` declares app shortcuts (`Name`, `ShortName`, `Description`, `Url`, `Icons`), shown on long-press of the installed icon on Android and in the desktop jump list. Entries without a name or url, or with a url that is not http or https, are left out. A new advisory readiness check, "App shortcuts", names those, shortcuts on another origin, shortcuts outside `Scope`, and shortcuts without a 96x96 or larger icon. It never blocks ([#10](https://github.com/BaryoDev/umbraco-pwa/issues/10))
- `Manifest:Scope`, unset by default. When set it is written to the manifest as `scope`; left unset, the manifest is unchanged ([#10](https://github.com/BaryoDev/umbraco-pwa/issues/10))
- The dashboard's device table loads one page at a time from `installs/page`, with Previous and Next and a "Showing X to Y of Z" line, so a busy site no longer sends every device to the backoffice ([#35](https://github.com/BaryoDev/umbraco-pwa/issues/35))
- Each device reports which service worker shell it runs and when that shell activated, so devices stuck on a stale worker show up. The shell version is a hash generated from the worker itself, not a setting. The dashboard shows the spread, such as "38% of installed devices are on shell abc1234, activated 21 days ago", from `IPwaInstallService.GetShellSpreadAsync` and `GET /umbraco/management/api/v1/baryodev/pwa/installs/shells`. A new migration step adds two nullable columns, `shellVersion` and `shellUpdatedAt`. Nothing new is stored or sent when `TrackInstalls` is off ([#23](https://github.com/BaryoDev/umbraco-pwa/issues/23))
- An opt-in install funnel shows how many devices were offered the install prompt, saw it, dismissed it and accepted it. It is off by default: set `TrackInstallFunnel` to `true`, with `TrackInstalls` on. Only browsers that offer an install prompt (Chrome, Edge and other Chromium browsers) are counted, and the dashboard says how many devices are left out. From `IPwaInstallService.GetInstallFunnelAsync` and `GET /umbraco/management/api/v1/baryodev/pwa/installs/funnel`. A new migration step adds four nullable columns, `promptEligibleAt`, `promptShownAt`, `promptOutcome` and `dismissCount`. With the switch off the client sends none of them and the server stores none ([#22](https://github.com/BaryoDev/umbraco-pwa/issues/22))
- Opt-in offline use counters: per calendar month (UTC), how many navigations the network could not answer and the cache did, and how many requests the cache answered because the network could not. It is off by default: set `TrackOfflineUse` to `true`, with `TrackInstalls` on. The counters are the month and the two numbers and carry no URL or path. They travel with the existing report and are stored on that device's row. The dashboard shows this month's totals and the split by platform, from `IPwaInstallService.GetOfflineUseAsync` and `GET /umbraco/management/api/v1/baryodev/pwa/installs/offline?month=yyyy-MM`. A new migration step adds three nullable columns, `offlineMonth`, `offlineLaunches` and `cacheServedCount`. With the switch off the worker counts nothing and the server stores nothing ([#24](https://github.com/BaryoDev/umbraco-pwa/issues/24))
- Opt-in retention: whether an install is still opened 7 and 30 days later. It is off by default: set `TrackActiveDays` to `true`, with `TrackInstalls` on. For each device installed while the switch is on, the server keeps one bit per day for days 1 to 62 after the install and the time of the last app launch, never a row or a count per visit. The dashboard shows day 7 and day 30 retention and the median number of days the app was opened in its first month, each with its window in the text, from `IPwaInstallService.GetRetentionAsync` and `GET /umbraco/management/api/v1/baryodev/pwa/installs/retention`. A new migration step adds three nullable columns, `activeDayBase`, `activeDayMask` and `lastLaunchAt`. `RetentionDays` between 1 and 30 deletes devices not seen at all for that long before they reach the day 30 count, which can make retention read high ([#25](https://github.com/BaryoDev/umbraco-pwa/issues/25))

### Changed

- `GetAllAsync` breaks ties on `lastSeenAt` by device id, so it returns rows in the same order as the new page read ([#35](https://github.com/BaryoDev/umbraco-pwa/issues/35))
- Added a `packages.lock.json` for the package project, and CI and the release workflow restore with `--locked-mode`. The package reference ranges are unchanged, so supported Umbraco versions stay 16, 17 and 18.
- The dashboard's Installed tile now says it counts every browser that ever installed the app and that uninstalls cannot be seen, and the Active tile reads "N of M installs seen in the last 30 days". The numbers are the same ([#25](https://github.com/BaryoDev/umbraco-pwa/issues/25))

### Fixed

- The install prompt's button text was white on the default white theme colour, so it could not be read. The install prompt and the new update notice now pick black or white button text by contrast with `AccentColor` (or `ThemeColor`) ([#11](https://github.com/BaryoDev/umbraco-pwa/issues/11))
- On a site mounted under a path base, the install prompt still showed on `HideOnPaths` such as the backoffice. The check now compares paths relative to the site ([#11](https://github.com/BaryoDev/umbraco-pwa/issues/11))
- A browser in full screen (F11) is no longer stored as an install. The server counts `fullscreen` as installed only when `Manifest.Display` is `fullscreen`, as the client script already did ([#196](https://github.com/BaryoDev/umbraco-pwa/issues/196)). Rows stored before this fix are not changed, so a device that reported `fullscreen` while the manifest display was not `fullscreen` may still show as installed. Rows in the `BaryoDevPwaInstall` table where `displayMode` = 'fullscreen' and `installed` = 1 are candidates, not a certain list: `displayMode` holds only the latest report, so a real install that later reported `fullscreen` matches too. Check them before changing anything (`installedAt` shows when the flag was set)

### Security

- Pinned MailKit and MimeKit 4.18.2, MessagePack 3.1.12 and, on net10.0, Microsoft.OpenApi 2.7.5. Umbraco brings older versions with published advisories, and a direct reference is the only way the fix reaches a site that installs this package. A site now resolves at least these versions.

## [0.7.0] - 2026-11-14

### Changed

- **`RetentionDays` still defaults to `0` (keep forever). 400 is now the recommended value.** Set
  `BaryoDev:Pwa:RetentionDays` to `400` to delete rows not seen for 400 days. Nothing is deleted
  unless you set it.
- **The report rate limit partitions IPv6 callers by their /64 prefix.** IPv4 callers still use the
  full address, and an IPv4-mapped IPv6 address counts as IPv4. One IPv6 subscriber can no longer
  get a fresh budget per address.
- **The service worker bounds its runtime caches.** Each of the shell and API caches keeps at most
  200 entries and evicts the oldest first. The offline fallback is never evicted. Cache names are
  unchanged, so existing caches stay readable. An existing cache over 200 entries is trimmed to 200
  on its first write after the worker updates. Runtime responses with `Vary: Cookie` are no longer
  cached. The install-time fallback precache is unchanged. A service worker cannot read
  `Set-Cookie`, so a site that sets per-visitor cookies on anonymous pages should send
  `Cache-Control: private` on them, or those pages may be cached for offline.
- **The client sends no report when both `localStorage` and `sessionStorage` are blocked.** It used
  to mint a new id per page load and add a row per page view.
- **Docs call `launchCount` a count of page loads.** It always counted reported page loads, not
  launches. The stored field, the column and the JSON name are unchanged.

### Fixed

- **A visitor with blocked storage adds fewer rows.** The client minted a new ephemeral device id on
  every call when `localStorage` threw. It now keeps one id per page, and per tab when
  `sessionStorage` works. When both are blocked, a site with several pages per visit still adds one
  row per page view, because each page load starts with no id. The client entry under Changed covers that case.
- **The service worker now honours the path base.** Under `/app`, the backoffice at `/app/umbraco/`
  was not skipped, `/app/api/` was not network-first, and the install-time fetch of the navigation
  fallback hit the domain root. The worker is generated with the same path base the client gets.
  Configured `SkipPaths`, `ApiPrefix`, `NavigationFallback` and `ImportScripts` stay relative to
  the site and are prefixed by the worker.
- **`live-demo.yml` passes `base_url` through the environment** instead of expanding it into the
  shell source.
- **The publish job requires a green `ci.yml` run on the tagged commit.** It used to test Umbraco
  18.1.0 only and did not depend on CI. CI now also runs the lowest version each advertised range
  claims, 16.0.0 and 17.0.0.

### Added

- **A dropped install report is logged.** When the per-address limit drops a report, one warning
  per minute says so, with no address in it. Behind a proxy without forwarded headers every
  visitor shares one budget, and nothing said so.
- `IPwaAssetGenerator.ServiceWorker(string pathBase)`, a default interface method like
  `Client(string pathBase)`.
- The README says that one manifest and one options object serve every hostname, install rows have
  no host column, and multi-site is not supported. It also lists exactly which Umbraco versions CI
  tests.

- **The readiness dashboard warns when a proxy terminates TLS and the app is not told.** An advisory
  "Forwarded headers" check fires when a request arrives over HTTP with `X-Forwarded-Proto: https`.
  That is the case where the backoffice login fails with OpenIddict `ID2083`. It points at
  `UseForwardedHeaders` and at `KnownProxies`. No configuration or API change.

### Changed

- **Plain assets are stale-while-revalidate.** A cached script, style or image still answers at
  once, and the worker now refreshes it from the network on the same request. They used to be
  cache-first and were never revalidated, so a file changed on the server stayed stale until
  `ServiceWorker.Version` changed. The refresh is a conditional request, so an unchanged file costs a 304, and a refused cache
  write never fails the request. Partial (206) responses are no longer offered to the cache.
  No configuration or API change.

### Documentation

- **The README says what the worker caches and for how long.**

## [0.6.0] - 2026-11-09

### Added

- **`ServiceWorker.ImportScripts`.** A list of root-relative script paths the generated worker
  loads with `importScripts`, so a site can add push or sync handlers. Invalid entries are dropped
  and named by the readiness check.

### Changed

- **The install prompt waits for an engaged visitor.** It used to appear on the first page view.
  It now shows from the second visit (counted by day) and after the visitor scrolls 50% of a page
  or spends 30 seconds on it. Set `InstallPrompt.MinVisits`, `MinScrollPercent` and
  `MinSecondsOnPage` to change this. Three new options, no other API changes.

## [0.5.4] - 2026-10-27

### Fixed

- **The dashboard mounts on Umbraco 17 and 18.** Those versions call `provideContext()` on a
  dashboard element as they mount it. The dashboard was a plain `HTMLElement` without that method,
  so the mount threw `provideContext is not a function` and Settings > PWA stayed empty. It now
  extends Umbraco's `UmbElementMixin`, loaded from the backoffice import map. ([#169])

0.5.3 said the dashboard worked on Umbraco 16 to 18. On 17 and 18 it did not: this error came
before the token fix in 0.5.3 could run. The automated tests load the dashboard outside the real
backoffice, so they did not see it.

No API, configuration or schema changes.

## [0.5.3] - 2026-10-27

### Fixed

- **The dashboard works on Umbraco 16 to 18.** It read its token from the Umbraco 13 backoffice
  global, which later versions do not have, so every request came back 401 and the dashboard
  showed nothing. It now asks the backoffice auth context for the token. ([#165])

### Changed

- **`System.Security.Cryptography.Xml` is pinned to 10.0.14 on every target, and
  `System.Security.Cryptography.Pkcs` is pinned to 10.0.14.** Both have advisories published in
  October 2026. The package uses neither; Umbraco brings in the vulnerable versions, and Umbraco
  pin both themselves. New advisories in MessagePack and ImageSharp, which also come from Umbraco,
  are suppressed with links to the Umbraco changes that fix them.

No API, configuration or schema changes.

## [0.5.2] - 2026-10-02

### Changed

- **On Umbraco 16 the pinned `System.Security.Cryptography.Xml` moves from 9.0.19 to 10.0.12.**
  The package does not use the library. It pins it because Umbraco brings in a vulnerable version
  transitively, and the pin is what a site installing this package ends up resolving. Umbraco 17
  and 18 sites are unchanged at 10.0.11. ([#138])
- The generated client script now runs in a real browser in the test suite: registration, the
  install banner, the report it sends and the backoffice skip, 15 tests. Nothing in the script
  changed. ([#49])
- The Marketplace listing is also filed under Campaign & Marketing and carries five more tags.
  ([#59])

No API, configuration or schema changes.

## [0.5.1] - 2026-09-24

### Fixed

- **The service worker no longer caches the backoffice when it is opened as `/umbraco`.** The skip
  check matched `/umbraco/` as a prefix, and `/umbraco` without the slash serves the backoffice
  directly, so its HTML went into the shell cache and was served offline. A `SkipPaths` entry
  ending in `/` now also matches the same path without the slash.

- **The backoffice manifest declares the NuGet package id, so install telemetry reaches the
  listing.** Umbraco identifies a package in telemetry by the manifest `id`, falling back to the
  manifest `name` and then the `App_Plugins` folder name. Both fallbacks are `BaryoDev.Pwa` here
  while the Marketplace listing is keyed on `BaryoDev.Umbraco.Pwa`, so installs on
  telemetry-enabled sites were counted against a name the listing does not use, and the "Most
  popular" ranking never saw them. The `App_Plugins` folder name is unchanged, so nothing installed
  moves. ([#57])

### Changed

- A test now reads the csproj and fails when the manifest `id` is not `<PackageId>` or the manifest
  `version` is not `<Version>`, rather than the release checklist asking someone to remember. The
  version half of that drifted once already and shipped four releases reading `0.1.0`. ([#57],
  [#58], [#65])
- The release section of `CLAUDE.md` now says to wait for NuGet's search index before requesting a
  Marketplace sync, because the Marketplace reads that index. On 0.5.0 the package was restorable
  about 40 minutes before it was searchable. ([#65])

## [0.5.0] - 2026-09-02

### Security

- **The readiness check can no longer be used to probe the network the server sits on.** It fetches
  whatever URL the icon configuration names, and it followed redirects with no check on where they
  led, so cloud instance metadata and anything on a private subnet were reachable, with open,
  closed and filtered distinguishable from the reply. The guard now runs in the connection callback
  rather than on the URL, so it covers every redirect hop and validates the address it then dials.
  ([#88], [#95])
- **Failure detail no longer carries the exception.** `ex.Message` reached the backoffice and the
  application log, and `HttpClient` messages name hosts and ports. ([#88], [#95])
- **`deviceId` is checked against a character set, not only truncated.** It arrives from an
  anonymous endpoint and is rendered into an administrator's dashboard. The escaping there was the
  only thing holding, while `SECURITY.md` described both halves as load-bearing. ([#98])
- **Pages rendered for a signed-in visitor are no longer cached by the service worker.** Cache
  Storage belongs to the browser profile rather than the visitor, so a member's pages were served
  to whoever picked the device up next. Umbraco sends no cache headers of its own, measured against
  a real instance, so the worker had nothing telling it to decline. The package now marks those
  responses `Cache-Control: private` and the worker's existing check does the rest, so the service
  worker is unchanged. A response that already carries a `Cache-Control` header is never
  overridden. `BaryoDev:Pwa:MarkSignedInResponsesPrivate` turns it off. ([#89])
- **A readiness warning** when a site has member-protected content, has turned that setting off,
  and has excluded nothing through `SkipPaths`. ([#89])
- **The report endpoint is rate limited per caller.** It inserts a row for each novel `deviceId`,
  which the client generates, so a loop with fresh ids inserted rows without limit. Default 120 a
  minute per address, `BaryoDev:Pwa:MaxReportsPerMinute`, zero to turn it off. The address
  partitions the limiter and is never stored, so `SECURITY.md`'s promise that no column identifies
  a visitor still holds. Declining still answers `202`, because a distinguishable response would
  say where the limit is and when it resets. ([#36])
- **The report body is capped at 4KB.** `deviceId` is cut to 100 characters only after the JSON has
  been parsed. ([#98])
- **The service worker's skip list is matched the way ASP.NET routes.** `URL.pathname` is
  case-sensitive and still percent-encoded, so `/Umbraco/`, `/UMBRACO/` and `/%75mbraco/` all
  served the backoffice while missing a skip list holding `/umbraco/`, and the login page landed in
  the shell cache. A site owner excluding `/members/` had the same hole at `/Members/`. Paths are
  now decoded and lowercased once before any comparison, in the worker and in the install prompt,
  and a test forbids reading `pathname` anywhere else. ([#115])
- **Every identity on the request is checked, not only the first.** `ClaimsPrincipal.Identity`
  returns the first identity, and Umbraco's preview middleware appends the backoffice one behind
  the framework's anonymous one. An editor previewing a draft therefore read as anonymous, and the
  draft was cached under the published URL. ([#116])
- **The protected-content check is removed rather than left looking enforced.** It handed
  `Request.Path` to an overload that wants a comma-separated node id path, so it never fired, while
  `SECURITY.md` and `THREAT-MODEL.md` both listed it as enforced. The claims go with it. A member
  reading protected content is signed in and covered by the rule above, and Umbraco redirects an
  unauthenticated visitor before the response is rendered. ([#117])
- **`System.Security.Cryptography.Xml` is pinned per target framework.** Umbraco resolves 8.0.0 on
  net10.0 and 9.0.4 on net9.0 through Examine, and both are inside the range of eight advisories,
  one of them a signature-verification bypass. Umbraco pin it internally, but the published
  Examine.Lucene nuspec does not carry the pin, so it never reached anyone installing this package.
  The pin is in this package's nuspec, so upgrading raises the floor for your site too. ([#90])

### Added

- **[THREAT-MODEL.md](THREAT-MODEL.md).** The four trust boundaries, what is enforced at each, and
  the thin spots named rather than left to be discovered. Written so a review has something to
  scope from and so a change that moves a boundary shows up as a change to that file.
- **[VERSIONING.md](VERSIONING.md).** What a version number promises from 1.0, named surface by
  surface, with the test that gates each one. Four of the five are not the assembly API and only
  that one had a gate.
- **A schema gate on the install table.** Every column, type, nullability and both indexes are
  pinned. A property added to the DTO without a migration step reaches a fresh install and never
  reaches an upgraded one, and until now nothing noticed. It also holds the schema half of
  `SECURITY.md`'s promise that no column identifies a visitor.
- `PwaOptions.MarkSignedInResponsesPrivate`, an addition to the public surface. ([#89])
- `PwaOptions.MaxReportsPerMinute`, and the filter attribute on the report action. Both are
  additions to the public surface. ([#36])
- `[RequestSizeLimit(4096)]` on the report action, which is an addition to the public surface.
  ([#98])
- **An SBOM and a build provenance attestation** on every published release. CycloneDX lists the
  dependency tree, which is what an agency's procurement asks for before a package goes into a
  client site. The attestation proves the bytes came from this workflow at this commit, and is
  checkable against the artifact attached to the GitHub release. ([#108])

### Changed

- **The report endpoint's documented contract is what the endpoint does.** `SECURITY.md`,
  `THREAT-MODEL.md`, `README.md` and the controller all said it always answers `202` with no body
  whatever happens. A well-formed report does, whether it was stored or rate limited; a malformed
  one is refused on shape with `400`, `415` or `413`. The property those documents exist to state,
  that the answer never varies with the content of a report, is now written down on its own instead
  of buried inside a claim that was false. ([#118])
- **The 4KB body cap is tested against a real server.** It is enforced by Kestrel, and the
  integration suite runs on TestServer, which never applies `MaxRequestBodySize`. An 8KB body came
  back `202` there while the cap looked covered. The test now runs against the live host. ([#118])

- **`SECURITY.md` said there was no outbound call to any third party at runtime.** That was not
  true: the readiness check probes a configured absolute icon URL, and it runs on every application
  start rather than only when an administrator asks. It now describes what actually happens, and
  what to configure to avoid it entirely. `CLAUDE.md`'s constraint list says the same. ([#88])
- Dependency advisories now fail the build in a dedicated CI job rather than only warning, and the
  job asserts that restore actually audited every project. ([#90])
- **The release path now runs every gate CI runs**, not the unit tests alone. The approval test, the
  advisory audit and the browser suite were all outside it. They run on pushes to main, so in
  practice they usually had run, and "usually" is not what a release gate means: a tag can be pushed
  at any commit. ([#108])

### Testing

- **The readiness endpoint is covered, and the authorization test can now fail.** It passed because
  Umbraco guards the whole management API, not because of this package's policy, so it would have
  stayed green with the policy removed. ([#103])


## [0.4.0] - 2026-08-27

### Added

- **`launch_handler` in the manifest.** Controls whether launching the installed app opens a new
  window or navigates one that is already open. Off unless configured: the key is omitted by
  default, so upgrading from 0.3.0 changes nothing on its own. A value the spec does not define is
  dropped rather than written out, because a browser silently ignores a `launch_handler` it cannot
  parse and an emitted typo would behave exactly like the feature working. ([#71])

### Changed

- **The dashboard summary is aggregated in the database** rather than by fetching every row and
  counting in memory. ([#75])

### Fixed

- **Concurrent first reports for the same device no longer race into duplicate rows.** The previous
  read-then-write pair could interleave across application processes. ([#76])

### Testing

None of this changes what the package does, and all of it changes what a green suite means.

- **The dashboard is now driven in a real browser.** The XSS regression test it replaces asserted
  that `dashboard.js` *contained the string* `escapeHtml(...)`, which is a claim about source text
  rather than behaviour and would have kept passing with the escaping applied to the wrong value.
  The replacement renders hostile values and asserts no element and no handler is created. ([#73])
- **Offline behaviour runs through a local forwarding proxy**, so disabling it takes the network
  away from the page and the service worker alike. The fallback test has a mirror that empties the
  caches and proves the navigation fails, which is what keeps the first one honest. ([#78])
- Startup handler guards and configuration switches covered. ([#72], [#74])
- Two suites had been sharing one page constant with opposite requirements, which turned `main` red
  after two individually green pull requests merged. ([#79])

## [0.3.0] - 2026-08-18

### Added

- **Browser tests.** The package generates JavaScript that runs in a browser, and until now nothing
  executed a line of it: every assertion was against generated text. That is how all three fixes
  below reached 0.2.0 with a green suite. `BaryoDev.Umbraco.Pwa.Browser.Tests` starts a real
  Umbraco on a loopback port and drives Chromium at it. ([#41])
- `CLAUDE.md`, recording the conventions this repository already followed but had never written
  down.

### Changed

- **Marketplace listing metadata corrected.** `umbraco-marketplace.json` carried `BugsUrl` and
  `SourceCodeUrl`, neither of which is in the Marketplace schema, so both were silently ignored and
  the listing carried no issue tracker link at all. The supported field is `IssueTrackerUrl`.
  `LicenseType` moved to `LicenseTypes`, and the package is now flagged as looking for
  contributors. ([#42])
- **`PackageReleaseNotes` is set for the first time**, so NuGet shows a changelog. The Marketplace
  schema has no field for one, which makes this the only place a release is described to someone
  deciding whether to upgrade.

### Fixed

- **The service worker precached nothing, so the offline page was usually missing.** The install
  handler was `self.skipWaiting()` and nothing else, which meant the navigation fallback was only
  in the cache if the visitor happened to have loaded it while online. Someone who installed the
  app from a deep page and then lost connection got the browser's own error page. The fallback is
  now precached during `install`, and a fallback that will not fetch is caught rather than left to
  abort the install. ([#30])


- **The navigation branch cached error responses.** Its two neighbouring branches checked
  `resp.ok` before writing to the cache and this one checked nothing, so a 404 or a maintenance
  page served during a deploy was stored under that URL and served offline until the cache version
  changed. The test added with the fix asserts structurally that no cache write anywhere in the
  worker is unguarded, so a branch added later is covered too. ([#31])


- **The worker stored responses the server said not to store.** Nothing anywhere in it read a
  response header, so `Cache-Control: no-store` and `private` were ignored in all three branches,
  as was a redirect. Cache Storage enforces no HTTP semantics of its own; the worker now applies
  them itself in one place. Two parts of [#32] are still open: whether `/media/` belongs in the
  default `SkipPaths`, and whether plain assets should stay cache-first. ([#32])


## [0.2.0] - 2026-08-17

### Added

- **`IPwaAssetGenerator.Client(string pathBase)`.** An overload rather than a default argument on
  the existing `Client()`, because rewriting a method in place would have made a bug fix a major.
  It carries a default interface implementation that returns the root-relative script, so an
  outside class implementing only `Client()` still compiles and keeps the behaviour it already had.

- **Readiness now checks the start URL resolves to something.** A site could install cleanly with
  every other check green and open on Umbraco's "no published content" page, because `StartUrl`
  defaults to `/`. Found on a real iPhone. The check distinguishes a static file under `wwwroot`,
  a published Umbraco route, and neither, and it is blocking rather than advisory. ([#16])
- **PWA readiness is now checked once at application startup.** Failed installability checks are
  written to the application log with their actionable details, making configuration problems
  visible without opening the backoffice dashboard. ([#4])
- `LICENSE`, `SECURITY.md`, this changelog, and issue and pull request templates.

### Changed

- Marketplace listing description rewritten so the first sentence survives truncation on a
  listing card, which cuts around 120 characters. Reported by @bharathh866. ([#5])

### Fixed

- **The client wrote both of its URLs from the domain root.** `fetch("/umbraco/pwa/api/report")`
  and `navigator.serviceWorker.register("/sw.js")` ignored the application's path base, so on a
  site served under a prefix install reports went nowhere and the service worker never registered,
  silently costing the site its offline support. Both are now written from the path base, and the
  registration states its scope.

- **A browser in fullscreen counted as an install.** `(display-mode: fullscreen)` matches a browser
  someone pressed F11 in, not only an installed app, so any visitor who went fullscreen was
  recorded as installed. It now counts only when the site's own manifest asks for fullscreen.

- The Docker build for the demo site failed with `NU1015` because it never copied
  `tests/Directory.Packages.props`.

## [0.1.0] - 2026-08-13

First release.

### Added

- Generated `/manifest.webmanifest`, `/sw.js` and `/baryodev-pwa.js`, all served from the
  application root because a service worker only controls pages at or below its own URL.
- Install prompt with platform-specific behaviour. Android and desktop Chrome wait for
  `beforeinstallprompt`; iOS shows Share then Add to Home Screen instructions, since it has no
  install API. Suppressed in the backoffice, and dismissal is remembered.
- A **PWA** dashboard in the Settings section showing installed devices, install rate, 30-day
  active count and a device table.
- Install tracking that stays in the site's own database. One row per browser, keyed by an id the
  browser generates for itself. No IP address, no user agent, no visitor identity of any kind.
- Installability preflight, which names the condition a browser is enforcing silently. Built after
  a deployment where the manifest pointed at icons returning 404 and Chrome quietly declined to
  offer installation.
- Support for Umbraco 16, 17 and 18, with CI running the suite against each.

[Unreleased]: https://github.com/BaryoDev/umbraco-pwa/compare/v0.8.0...HEAD
[0.8.0]: https://github.com/BaryoDev/umbraco-pwa/compare/v0.7.0...v0.8.0
[0.7.0]: https://github.com/BaryoDev/umbraco-pwa/compare/v0.6.0...v0.7.0
[0.6.0]: https://github.com/BaryoDev/umbraco-pwa/compare/v0.5.4...v0.6.0
[0.5.4]: https://github.com/BaryoDev/umbraco-pwa/compare/v0.5.3...v0.5.4
[0.5.3]: https://github.com/BaryoDev/umbraco-pwa/compare/v0.5.2...v0.5.3
[0.5.2]: https://github.com/BaryoDev/umbraco-pwa/compare/v0.5.1...v0.5.2
[0.5.1]: https://github.com/BaryoDev/umbraco-pwa/compare/v0.5.0...v0.5.1
[0.5.0]: https://github.com/BaryoDev/umbraco-pwa/compare/v0.4.0...v0.5.0
[0.4.0]: https://github.com/BaryoDev/umbraco-pwa/compare/v0.3.0...v0.4.0
[0.3.0]: https://github.com/BaryoDev/umbraco-pwa/compare/v0.2.0...v0.3.0
[0.2.0]: https://github.com/BaryoDev/umbraco-pwa/compare/v0.1.0...v0.2.0
[0.1.0]: https://github.com/BaryoDev/umbraco-pwa/releases/tag/v0.1.0
[#5]: https://github.com/BaryoDev/umbraco-pwa/issues/5
[#16]: https://github.com/BaryoDev/umbraco-pwa/issues/16
[#4]: https://github.com/BaryoDev/umbraco-pwa/issues/4
[#30]: https://github.com/BaryoDev/umbraco-pwa/issues/30
[#31]: https://github.com/BaryoDev/umbraco-pwa/issues/31
[#32]: https://github.com/BaryoDev/umbraco-pwa/issues/32
[#41]: https://github.com/BaryoDev/umbraco-pwa/pull/41
[#42]: https://github.com/BaryoDev/umbraco-pwa/pull/42
[#71]: https://github.com/BaryoDev/umbraco-pwa/pull/71
[#72]: https://github.com/BaryoDev/umbraco-pwa/pull/72
[#73]: https://github.com/BaryoDev/umbraco-pwa/pull/73
[#74]: https://github.com/BaryoDev/umbraco-pwa/pull/74
[#75]: https://github.com/BaryoDev/umbraco-pwa/pull/75
[#76]: https://github.com/BaryoDev/umbraco-pwa/pull/76
[#78]: https://github.com/BaryoDev/umbraco-pwa/pull/78
[#79]: https://github.com/BaryoDev/umbraco-pwa/pull/79
[#36]: https://github.com/BaryoDev/umbraco-pwa/issues/36
[#88]: https://github.com/BaryoDev/umbraco-pwa/issues/88
[#89]: https://github.com/BaryoDev/umbraco-pwa/issues/89
[#90]: https://github.com/BaryoDev/umbraco-pwa/pull/90
[#95]: https://github.com/BaryoDev/umbraco-pwa/pull/95
[#98]: https://github.com/BaryoDev/umbraco-pwa/pull/98
[#103]: https://github.com/BaryoDev/umbraco-pwa/pull/103
[#108]: https://github.com/BaryoDev/umbraco-pwa/pull/108
[#115]: https://github.com/BaryoDev/umbraco-pwa/issues/115
[#116]: https://github.com/BaryoDev/umbraco-pwa/issues/116
[#117]: https://github.com/BaryoDev/umbraco-pwa/issues/117
[#118]: https://github.com/BaryoDev/umbraco-pwa/issues/118
[#57]: https://github.com/BaryoDev/umbraco-pwa/issues/57
[#58]: https://github.com/BaryoDev/umbraco-pwa/issues/58
[#65]: https://github.com/BaryoDev/umbraco-pwa/issues/65
[#138]: https://github.com/BaryoDev/umbraco-pwa/pull/138
[#169]: https://github.com/BaryoDev/umbraco-pwa/pull/169
[#165]: https://github.com/BaryoDev/umbraco-pwa/pull/165
[#49]: https://github.com/BaryoDev/umbraco-pwa/issues/49
[#59]: https://github.com/BaryoDev/umbraco-pwa/issues/59
