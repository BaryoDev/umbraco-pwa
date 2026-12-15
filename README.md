# PWA for Umbraco

Turn an Umbraco site into an installable, offline-capable app, and see who installed it **from the
backoffice you are already signed into**.

Free, MIT, and self-hosted. The install data lands in your own database and never leaves your
server, so there is no third-party dashboard to log into and no processor to declare.

## Install

```sh
dotnet add package BaryoDev.Umbraco.Pwa
```

That is the whole installation. On the next start the package creates its table, registers its
endpoints, and adds a **PWA** dashboard to the Settings section.

Then add two lines to your site layout:

```html
<link rel="manifest" href="/manifest.webmanifest" />
<script src="/baryodev-pwa.js" defer></script>
```

The script registers the service worker and reports install status. There is no build step, no npm
dependency and no JavaScript to write.

## Configure

Everything has a working default. A site that adds nothing to `appsettings.json` still gets a
manifest, a service worker and install tracking.

```jsonc
{
  "BaryoDev": {
    "Pwa": {
      "Manifest": {
        "Name": "Contoso",
        "ShortName": "Contoso",
        "ThemeColor": "#1b1721",
        "Icons": [
          { "Src": "/media/icon-192.png", "Sizes": "192x192", "Type": "image/png" },
          { "Src": "/media/icon-512.png", "Sizes": "512x512", "Type": "image/png" },
          { "Src": "/media/icon-maskable.png", "Sizes": "512x512", "Type": "image/png", "Purpose": "maskable" }
        ]
      },
      "ServiceWorker": {
        "CachePrefix": "contoso",
        "ApiPrefix": "/api/",
        "SkipPaths": ["/umbraco/"]
      }
    }
  }
}
```

**Chrome will not offer to install a site without a 192px and a 512px icon**, so those two entries
are the difference between the package working and appearing not to.

Screenshots are optional. Chrome shows its richer install dialogue on mobile when at least one has
`FormFactor` set to `narrow`, and on desktop when at least one is `wide`. Declare both to cover
both. A `FormFactor` other than `narrow` or `wide`
is left out of the manifest, and the readiness check (advisory, never blocking) names it.

```jsonc
"Manifest": {
  "Screenshots": [
    { "Src": "/media/shot-narrow.png", "Sizes": "1080x1920", "Type": "image/png", "FormFactor": "narrow", "Label": "Home page" },
    { "Src": "/media/shot-wide.png", "Sizes": "1920x1080", "Type": "image/png", "FormFactor": "wide" }
  ]
}
```

Shortcuts are optional. They appear on long-press of the installed icon on Android and in the
desktop jump list; iOS ignores them. An entry needs a `Name` and a `Url`, otherwise it is left out
of the manifest. `Url` is written as configured, so it is not prefixed with the path base. Android
shows a generic icon for a shortcut without a 96x96 or larger icon. A `Url` with a scheme other than
http or https is left out. The readiness check (advisory, never blocking) names these, and also
names shortcuts on another origin (browsers ignore them) and, when `Manifest:Scope` is set, shortcuts
outside it.

`Manifest:Scope` is optional and unset by default. When set, such as `/app/`, it is written to the
manifest as `scope`, which limits the pages that open inside the installed app. Left unset, browsers
use the folder of the start url.

`Manifest:Orientation` is optional and unset by default, which leaves `orientation` out of the
manifest so the device decides. Set it to one of `any`, `natural`, `landscape`, `landscape-primary`,
`landscape-secondary`, `portrait`, `portrait-primary` or `portrait-secondary` to lock the installed
app. Any other value is left out of the manifest.

```jsonc
"Manifest": {
  "Shortcuts": [
    {
      "Name": "Latest posts", "ShortName": "Blog", "Description": "Read the blog", "Url": "/blog",
      "Icons": [ { "Src": "/media/blog-96.png", "Sizes": "96x96", "Type": "image/png" } ]
    }
  ]
}
```

`Manifest:ShareTarget` is optional and unset by default. It adds the installed app to the share
sheet on Android and desktop Chromium. iOS does not support share targets. The package has no
receiving endpoint: `Action` is a page or controller on your site, so you can point it at any
content URL. It must be a path on this site (one leading `/`, no scheme, no `//`, no `#`, a query
string is fine) and is written as configured, so it is not prefixed with the path base. An invalid `Action` or `Method` leaves the whole share target out of the
manifest. `Params` are the names the browser fills in (`Title`, `Text`, `Url`), and each is left out
when empty. `Method` is `GET` (default) or `POST`. `Files` need `POST`, are ignored with `GET`, and
make the manifest declare `multipart/form-data`; a `POST` without files uses
`application/x-www-form-urlencoded`. The readiness check (advisory, never blocking) names an invalid
or out-of-scope `Action`, files with `GET`, file entries without a `Name` or an `Accept` value, and
a target that would share nothing.

A `GET` share puts the shared text in the URL, and the service worker caches a successful
navigation under its full URL like any other page, so add the action path to
`ServiceWorker:SkipPaths` to keep shared values out of the cache.

Sharing a link into a search or "save this" page, with `GET`. The site reads
`/save?title=...&text=...&link=...` from the query string:

```jsonc
"Manifest": {
  "ShareTarget": {
    "Action": "/save",
    "Params": { "Title": "title", "Text": "text", "Url": "link" }
  }
}
```

Sharing images with `POST`. The site reads the text fields and the files from the form body, for
example `Request.Form["title"]` and `Request.Form.Files["media"]` in a controller action that
accepts `POST /share`:

```jsonc
"Manifest": {
  "ShareTarget": {
    "Action": "/share",
    "Method": "POST",
    "Params": { "Title": "title", "Text": "text" },
    "Files": [ { "Name": "media", "Accept": [ "image/*", ".pdf" ] } ]
  }
}
```

| Setting | Default | Notes |
| --- | --- | --- |
| `TrackInstalls` | `true` | Off leaves the app behaviour and collects nothing |
| `TrackInstalledOnly` | `false` | On stores nothing until someone actually installs |
| `TrackInstallFunnel` | `false` | On also records the install funnel (see below). Off sends and stores none of it |
| `TrackOfflineUse` | `false` | On also counts offline launches and cache-served requests per month (see below). Off counts, sends and stores none of it |
| `TrackActiveDays` | `false` | On also records, for installs made while it is on, the days since install on which the app was opened (see below). Off stores none of it |
| `RetentionDays` | `0` | Zero keeps rows forever. Recommended: `400`, which deletes rows not seen for 400 days |
| `ServeAssets` | `true` | Off if the site already ships its own `sw.js` |
| `ServiceWorker.Version` | assembly version | Change per deploy to purge stale cached assets |
| `InstallPrompt.MinVisits` | `2` | The visit on which the install prompt may first show. Visits are counted by day. `0` or `1` allows the first visit |
| `InstallPrompt.MinScrollPercent` | `50` | Percent of the page the visitor must scroll first |
| `InstallPrompt.MinSecondsOnPage` | `30` | Seconds on one page that also count. Scroll or time is enough |
| `UpdateNotice.Enabled` | `false` | Off by default. Set to `true` to show a small "reload" notice when a new version takes over an open page. Never on a first install, and hidden on `InstallPrompt.HideOnPaths` |
| `UpdateNotice.Message` | `A new version is available.` | The notice text |
| `UpdateNotice.ButtonText` | `Reload` | The button text. The page only reloads when it is clicked |
| `UpdateNotice.DismissText` | `Dismiss` | The accessible label of the button that closes the notice without reloading. Blank falls back to the default, as for `ButtonText` |
| `OfflineNotice.Enabled` | `false` | Off by default. Set to `true` to show a small notice while the visitor's browser is offline, including when a page loads offline. It goes away when the connection returns, can be dismissed, and is hidden on `InstallPrompt.HideOnPaths` |
| `OfflineNotice.Message` | `You are offline. Some pages may not load until the connection is back.` | The notice text. Blank falls back to the default |
| `OfflineNotice.DismissText` | `Dismiss` | The accessible label of the button that closes the notice. Blank falls back to the default |

To turn the update notice on and set its texts:

```json
"UpdateNotice": {
  "Enabled": true, "Message": "A new version is ready.", "ButtonText": "Reload now" }
```

To turn the offline notice on:

```json
"OfflineNotice": {
  "Enabled": true, "Message": "You are offline." }
```

The install prompt waits for an engaged visitor. It shows on their second visit or later, and only
after they scroll half a page or stay 30 seconds. Set `MinScrollPercent` or `MinSecondsOnPage` to
`0` to drop the page wait (either one at `0` counts as already met), and `MinVisits` to `0` to show it on the first visit. If the browser
blocks storage, visits cannot be counted and the prompt stays hidden unless `MinVisits` is `0` or
`1`. Dismissing the prompt still hides it for good.

### Extending the service worker

To add your own handlers (push, background sync), list scripts for the worker to import:

```json
"ServiceWorker": {
  "ImportScripts": [ "/App_Plugins/BaryoDev.PostAlerts/push-sw.js" ]
}
```

They are loaded with `importScripts` as the first thing the worker does. Only paths on your own
site that start with a single `/` are accepted, and anything else is dropped and flagged in the
readiness check. Imported scripts run with the worker's full scope, so list only scripts you trust.

## What the worker caches

- **Pages** are fetched from the network first. A copy is kept only to answer when the visitor is offline, and the offline page is used when there is no copy.
- **API responses** under `ApiPrefix` (default `/api/`) are fetched live. A copy is kept only as an offline fallback, and offline requests with no copy get a 503.
- **Other same-origin files** (scripts, styles, images, media) are served from the cache when there is a copy, and revalidated in the background on the same request with a conditional request (an unchanged file costs a 304), so a changed file is current by the next view.
- **Never stored:** anything under `SkipPaths` (the backoffice by default), other origins, error responses, redirects, partial (206) responses, and any response with `Cache-Control: no-store` or `private`, and any response with `Vary: Cookie`. Responses for signed-in visitors are marked `private` by default. A service worker cannot read `Set-Cookie`, so a site that sets per-visitor cookies on anonymous pages should send `Cache-Control: private` on them, or those pages may be cached for offline. Each runtime cache keeps at most 200 entries and evicts the oldest first; the offline fallback is never evicted.
- **How long:** until the next refresh replaces it, or until `ServiceWorker.Version` changes, which clears everything.

Media files are served publicly by Umbraco, since public access protects content pages, not files in `/media/`. If you protect files some other way, add their path to `SkipPaths`.

## It tells you why it is not working

Browsers enforce installability silently. Miss a 512px icon, or point at one that 404s, and Chrome
simply never offers to install your site. Nothing errors and nothing logs.

The dashboard runs a preflight and names the failing condition:

- served over HTTPS (a service worker will not register otherwise, localhost excepted)
- manifest has a name
- display mode is app-like rather than `browser`
- a 192px and a 512px icon are configured **and actually reachable**
- a maskable icon, advisory: without one Android crops your icon into a white circle

This check exists because it caught a real failure while this package's own demo was being
deployed.

## Editing the manifest from the backoffice

The PWA dashboard in the Settings section has a **Manifest** box. It edits the name, short name,
start URL, description, display mode, orientation, theme colour and background colour, with no
deploy.

- **appsettings stays the fallback.** A field you leave blank uses the appsettings value, which is
  shown as the placeholder. Each field is tagged "from appsettings" or "edited", and "Use
  appsettings" clears just that field. "Reset all to appsettings" clears every saved field.
- **Who can use it:** anyone with access to the Settings section.
- **A save that would stop the site being installable is refused.** The error is shown beside the
  field and nothing is saved. Warnings that do not block are listed after a successful save.
- **Load-balanced sites:** the values are stored in the database, so a save reaches every server.
  If two editors save at once, the second is told someone else saved first and sees the stored
  values again instead of overwriting them.

### Using a content page as the offline page

The same box has an **Offline page** row. Pick any page of your site and visitors who lose their
connection see that page instead of `ServiceWorker:NavigationFallback`, so its wording, branding and
links are content. "Use the default offline page" clears the choice and the appsettings fallback
applies again. The row uses the backoffice's own page picker when it is loaded, and otherwise takes
the page's key.

- **The page must be public.** It is stored in the visitor's browser, so a page that is
  unpublished, in the recycle bin, protected with Umbraco public access (on the page or any page
  above it), or without a URL on this site is refused, and the error is shown beside the row.
- **What is precached.** At install the worker stores the page and the stylesheets, scripts and
  images its HTML names, so it is not unstyled offline. Only files on your own site, at most 30,
  never the backoffice or anything under `SkipPaths`, and a file that fails to load does not fail
  the install. A `<base href>`, `srcset` and lazy-load attributes such as `data-src` are not
  followed. This applies to a configured `NavigationFallback` as well: a site that sets one other
  than `/` gets the asset precache even if it never picks a page, so its worker text changes on
  upgrade and browsers install the new worker once. A site that leaves it at the default `/` gets
  the worker it had before plus a short cleanup that removes a page cached earlier as the fallback.
- **When the page goes away** (unpublished, moved to the recycle bin or deleted) the worker quietly
  goes back to the appsettings fallback. Renaming, moving or republishing the page updates the
  worker to its new URL, on every server of a load-balanced site. Member protection added to the
  page or a page above it is noticed when it is saved, and the options are checked again every time
  they rebuild.
- **Publishing the page itself makes installed apps fetch it again.** The worker carries
  a keyed hash of the page's update date, so after a publish of that page the worker
  changes, browsers install it at their next worker update, and the page is fetched again past the
  HTTP cache. Until then an installed app keeps the copy it has. The install fetch always bypasses
  the HTTP cache, for a configured fallback too.
- **Other changes do not.** A change to a page above it, a media item it shows, a child it lists,
  or a template or layout file does not change the page's own update date, so installed apps keep
  the old copy. Publish the page again to push such a change.
- **A refused page is removed from the cache.** If the install fetch is answered with a redirect
  elsewhere or a response that must not be stored, the copy installed earlier is deleted. If the
  site cannot be reached at that moment the earlier copy stays. A page at the same address that
  only differs by a trailing slash or letter case is still stored.
- **A page under a hostname cannot be chosen yet.** The offline page must be reachable at a
  relative URL on every hostname, so a page Umbraco gives an absolute URL for is refused. A change
  to domains or languages makes the choice be checked again.
- **A page that redirects is not stored.** If the page answers with a redirect, for example to a
  sign-in page, nothing is stored for it.

### Icons from one image

Choose one image from the media library and the manifest lists two icons made from it, followed by
any icon you configured with a `Purpose` containing `maskable`.

- **What is produced.** A 192 by 192 and a 512 by 512 PNG (purpose `any`) for the manifest, and a
  180 by 180 PNG for the Apple touch icon. The image should be square and at least 512 by 512. It is
  fitted with padding, never cropped.
- **Nothing is written to disk.** The sizes are URLs of Umbraco's own image pipeline, so it does the
  resizing on request and keeps its own cache. The URLs carry a short value taken from the media
  item's last save date, so saving the image again gives browsers a new URL.
- **Accepted files.** PNG, JPG, JPEG, WEBP or GIF. An SVG is refused with a message to export a PNG.
  An item that is missing, in the recycle bin or without a file is refused too, and the error names
  `icons`.
- **No maskable icon is made.** To get one, make your own image and list it in configuration with
  `"Purpose": "maskable"`. It is kept after the two generated icons. Splash screens are not
  generated either.
- **When the image goes away** the configured icons apply as before. The reason is in `icons.problem` of the settings `GET`, since the dashboard has no icons screen yet.
- **Apple touch icon.** The package does not write a head tag. `GET .../baryodev/pwa/settings`
  returns the 180 by 180 URL in `icons.files`, in the entry whose `purpose` is `apple-touch-icon`.
  Add one `<link rel="apple-touch-icon" href="...">` line to your layout's `<head>`, with that
  URL. It is the image's own address with the width, the height, `format=png` and a cache buster
  that changes when the image is replaced.

Send `{ "icons": { "mediaKey": "<key>" } }` in the settings `PUT` to choose an image, and
`{ "icons": { "mediaKey": null } }` to clear it. Leaving `icons` out keeps what is stored, and
`DELETE` clears it with the other saved fields.

## What it records

One row per browser, keyed by an id the browser generates for itself:

platform, display mode, whether it has ever run installed, first and last seen, and a count of page loads (the stored field is still called `launchCount`).

It also records which service worker version the device runs (`shellVersion`) and when that worker
activated on the device (`shellUpdatedAt`), so a device stuck on an old shell shows up on the
dashboard. The version is a short hash the package generates from the worker's own text, so it
changes whenever the worker does and is never something you set or have to remember. A page with no
controlling worker sends neither field, and nothing is sent or stored when `TrackInstalls` is off.

### Install funnel (opt-in)

With `TrackInstallFunnel` set to `true` the same row also holds four more fields, so the dashboard
can show how many people were offered the install and said no:

- `promptEligibleAt`: when the browser first fired `beforeinstallprompt`
- `promptShownAt`: when the page last called `prompt()`
- `promptOutcome`: `accepted` or `dismissed`, from the last `userChoice`
- `dismissCount`: how many times that device dismissed the dialogue. It never goes down

It is off by default. With it off the client script sends none of these and the server stores none,
even if a client sends them. `TrackInstalls: false` still means nothing is recorded at all.

**Browser limit.** Safari and Firefox fire no `beforeinstallprompt`, so eligible and prompted are
unknowable there, and iOS has no install API at all. The funnel is Chromium-only. Devices that never
fired the event are left out of the denominator rather than counted as ineligible, and the dashboard
shows how many tracked devices have no recorded install prompt event. That count includes every iOS
device, other browsers, and devices last seen before the funnel was turned on.

**`TrackInstalledOnly`.** That option stores nothing until a device installs, so a dismissal is
never stored and cannot be counted. With both on, the funnel undercounts dismissals, and the
dashboard says so.

### Offline use (opt-in)

With `TrackOfflineUse` set to `true` the service worker counts two numbers, and the same row holds
them for the latest month a device reported:

- `offlineLaunches`: a navigation the network failed to answer and the cache (or the offline
  fallback) answered. The worker measures this by what happened to the request, not by
  `navigator.onLine`, which reports true behind a captive portal or a dead connection. A launch with
  nothing cached is not counted, because nothing was served.
- `cacheServedCount`: a request the cache answered because the network could not. A cached asset
  whose background refresh reached the server is not counted. Offline navigations are in both.

The counters are per calendar month in UTC and restart at zero when the month changes. The worker
keeps them in memory and writes them to its own cache at most once every two seconds, so they
survive a worker restart. That write is best effort: counts made in the last two seconds before the
browser stops the worker can be lost, and so can counts whose write the browser refused, until a
later count writes again. The page sends the last values the worker gave it with the next report, like the shell
version. On the server a report for the same month keeps the larger values, a newer month replaces
them and an older month is ignored. The dashboard shows this month's totals and the split by platform.

**No URLs, no paths, no per-request data.** Only the month and the two numbers are stored or sent.

**Limits.** The first report in a new month can still carry the previous month's last stored
snapshot, because the report sends what the previous launch stored. What is lost is whatever was
counted after that snapshot was taken. The keep-the-larger rule matters when the counters reset but
the device id stays, for example when the worker's cache storage is cleared or evicted while
localStorage survives: the device then undercounts until it passes its earlier total. Clearing all
site data also removes the device id, so the device comes back as a new row.

It is off by default. With it off the worker counts nothing, the client script sends nothing new and
the server stores nothing new, even if a client sends it. A worker that is already installed keeps
its baked-in setting until it updates, so a device that has not fetched the new worker (offline, for
example) can keep counting locally until it does. The server stores nothing from it once the switch
is off. `TrackInstalls: false` still means nothing
is recorded at all.

### Retention: did the install stick (opt-in)

With `TrackActiveDays` set to `true` the server keeps three more values on the row of each device in
the cohort: the install day (UTC midnight), one bit per day for days 1 to 62 after the install, and the
time of the last app launch. Nothing is stored per visit: several launches on one day leave exactly the
same bit, so a sequence of visits cannot be rebuilt. The generated JavaScript only marks the install
report, and the server uses the report it already gets per launch.

- **Cohort:** a device joins only on the report that marks it installed for the first time while
  `TrackActiveDays` is on. A device installed before the switch was turned on never joins and its
  values stay empty.
- **App launch:** a report whose display mode is `standalone` or `minimal-ui` (or `fullscreen` when
  `Manifest.Display` is `fullscreen`). A browser-tab visit by an installed device does not count.
  The report a browser sends when the app is installed is marked as an install event and is not a
  launch: it sets no day and does not move the last launch time.
- **Day 7 and day 30:** of the cohort installs that are at least 7 (or 30) days old, how many opened
  the app on day 7 (or 30) or any later day. The install day itself always counts as active and is
  not used. The dashboard also shows the median number of distinct days opened in days 1 to 29,
  over installs at least 30 days old.

Uninstalls cannot be observed, so the "Installed" count includes every browser that ever installed,
and an install that was removed shows up as one that stopped opening the app.

It is off by default. Off, nothing new is stored, even for a device already in the cohort.
`TrackInstalls: false` still means nothing is recorded at all. Not to be confused with
`RetentionDays`, which deletes old rows.

`RetentionDays` deletes devices not seen for that many days (zero, the default, deletes nothing).
With it between 1 and 30, installs that
stopped opening the app are deleted before they reach the day 30 count, so day 30 retention reads
higher than it is. Keep `RetentionDays` well above 30 if you read these numbers.

**No IP address, no user agent string, no visitor identity.** The table answers "how many people
installed this, on what" without becoming a record of who visited.

## Endpoints

| Method | Route | Access |
| --- | --- | --- |
| `POST` | `/umbraco/pwa/api/report` | anonymous, by necessity |
| `GET` | `/umbraco/management/api/v1/baryodev/pwa/summary` | Settings section |
| `GET` | `/umbraco/management/api/v1/baryodev/pwa/installs` | Settings section |
| `GET` | `/umbraco/management/api/v1/baryodev/pwa/installs/shells` | Settings section |
| `GET` | `/umbraco/management/api/v1/baryodev/pwa/installs/funnel` | Settings section |
| `GET` | `/umbraco/management/api/v1/baryodev/pwa/installs/offline?month=yyyy-MM` | Settings section |
| `GET` | `/umbraco/management/api/v1/baryodev/pwa/installs/retention` | Settings section |
| `GET` | `/umbraco/management/api/v1/baryodev/pwa/readiness` | Settings section |
| `GET` | `/manifest.webmanifest`, `/sw.js`, `/baryodev-pwa.js` | anonymous |
| `GET` | `/umbraco/pwa/api/changes?since=` | anonymous, off by default (404 until `ServiceWorker:ContentSync:Enabled`) |

If the browser blocks both `localStorage` and `sessionStorage`, the client sends no report, because there is no way to keep one id across page loads.

A well-formed report always returns `202` with no body, whether it was stored or rate limited. It
is best-effort telemetry, so a client should never retry over it, and an answer that varied with
the report's content would let an anonymous caller probe which device ids exist. Malformed
requests are rejected on shape: `400`, `415` or `413`.

## Content changes endpoint

`ServiceWorker:ContentSync:Enabled` turns on `GET /umbraco/pwa/api/changes?since=<mark>`, which tells
a browser which public pages were published since it last asked. It is off by default, and while it is
off the endpoint answers `404` and nothing is recorded. The service worker side is described under
[Periodic sync in the worker](#periodic-sync-in-the-worker), and the page side under
[Registering the sync from the page](#registering-the-sync-from-the-page).

```json
{ "mark": "2026-01-15T09:30:00.0000000Z", "urls": ["/news/spring-update/"], "truncated": false }
```

- **`mark`** is an opaque cursor: pass it back unchanged as `since`, and do not parse or build one. A request with no `since`, or
  one that is unparseable or in the future, gets no URLs and a new mark, and a `since` older than 30
  days counts as 30 days. Only pages published more than 5 seconds ago are read, and a newer page is
  returned by a later call. That settle window covers the delay between a publish being stamped and
  committed and the URL cache catching up. It is not a delivery promise: servers whose clocks differ
  by more than the window can miss a page until its next publish. When everything after `since` was
  read, the mark is the server's time minus 5 seconds.
- **`urls`** are paths on the site, oldest publish first, at most `MaxPages` (default 20, never more
  than 50). `truncated` means rows were left unread: call again with the returned mark to get the
  rest. Each request reads at most `MaxPages` times 3 rows, and the mark then points at the last row
  read, so pages published together are reached across calls even when there are more than `MaxPages`.
  A page is listed once.
- **Never returned:** unpublished or trashed pages, pages behind Umbraco public access (the page or any
  ancestor), pages with no URL, anything under the backoffice or a `ServiceWorker:SkipPaths` entry, and
  publish times. All of this is checked against the live content at request time, not when the page was
  published. A page with no template is listed and answers `404` when fetched. Variant pages are listed
  under the default culture's URL only. A page whose URL depends on an assigned domain is left out.
- **Recording:** a publish writes one row (node key and UTC time) to `BaryoDevPwaContentChange`. Unpublish,
  trash and delete remove it, and rows older than 30 days are deleted daily. No visitor data is kept.
- **Limits:** `MaxRequestsPerMinute` (default 30) per caller, then `429` with `Retry-After`. Behind a
  proxy or CDN the limit is per forwarded address only when the site uses forwarded headers, and
  otherwise all visitors share one bucket (the report endpoint behaves the same way). The limiter
  keeps the caller's address (IPv6 /64) in process memory for the limit window and persists
  nothing. While the endpoint is off, requests take no permit and answer `404`. The
  response is `Cache-Control: no-store`. `MinIntervalHours` (default 24) is advice for the client.

```json
{ "BaryoDev": { "Pwa": { "ServiceWorker": { "ContentSync": { "Enabled": true } } } } }
```

### Periodic sync in the worker

With `ContentSync:Enabled` on, the generated worker also handles a `periodicsync` event whose tag is
`baryodev-pwa-content`. With it off the worker has no such handler and is unchanged. On the event it:

1. reads the last mark it stored (in the `-meta` cache; it is a time the server chose and identifies
   no one) and asks the changes endpoint, sending `since` only when it has a mark. Credentials are
   omitted and the browser's HTTP cache is bypassed. Any answer other than `200`, a network error, a
   list over 64 KB or a mark that is not 1 to 199 characters ends the run and leaves the mark as it was;
2. takes at most `MaxPages` URLs, and skips any that are not a path on the site, are under the
   backoffice, the API prefix or `SkipPaths`, which is the same rule navigations use;
3. fetches each page without credentials, so a signed-in member's version is never what is cached,
   and stores it only when a navigation would have: `200`, not `no-store` or `private`, no `Vary: Cookie`,
   not redirected. Pages are stored in the cache navigations read from, under the exact URL listed, so
   an offline navigation finds a synced page only by that exact URL;
4. limits a page to 1 MB and a run to 4 MB. Each read is limited by the page limit and by what is left
   of the run. The size is checked before the body is buffered, from `Content-Length` when present and
   otherwise while reading, which is cancelled once over the limit. Page fetches bypass the browser's
   HTTP cache, so a page republished after an earlier fetch is never answered with the old body.

Every fetch, the endpoint and each page, is cut off after 10 seconds where the browser supports
`AbortSignal.timeout`. A page that times out is retried by a later run, and the pages after it are
still tried.

The mark moves only when every listed page is either stored or will never be cacheable. These
outcomes count as never cacheable and let the mark move: a `404`, a `410` or any other `4xx` except
those below, a response a navigation would not store, a path the worker skips, and a single page over 1 MB.
These leave a page unfinished: a network error or timeout, a `5xx`, a `408`, `425` or `429`, and a run
that reaches the 4 MB budget (a page within 1 MB that does not fit in what is left of the run stops the
run).

When a run leaves pages unfinished, the worker keeps the old mark, remembers the mark the endpoint
returned for that batch, and keeps the list of pages from that batch that are not finished yet (at most
`MaxPages`, each at most 2000 characters). This is the pending batch. The next run does not ask the
endpoint: it works through the pending pages with the same rules and limits, and pages that finish
leave the list. When the list is empty the mark moves to the one the endpoint returned for the batch.
Because the endpoint is not asked in between, a page republished while a batch is pending is listed
again by the request that follows, which carries the new mark. A page that keeps failing holds its batch,
so a batch is dropped once it is more than 7 days old, and the mark then moves to the batch's mark.
The endpoint's 30 day window also bounds how long such a page can matter.

A list longer than the worker's `MaxPages` (an older worker after the option was raised) is handled
differently: the first `MaxPages` are processed, but no pending batch and no new mark is stored, and the
next run asks again. Nothing is logged.

### Registering the sync from the page

With `ContentSync:Enabled` on, `baryodev-pwa.js` registers the periodic sync once the service worker
is active, when all of these hold:

- the registration has `periodicSync` (Chromium browsers only);
- the app is running installed, using the same check as the install reports (`standalone` or
  `minimal-ui`, or `fullscreen` when the manifest asks for it, or iOS `navigator.standalone`);
- `navigator.permissions.query({ name: "periodic-background-sync" })` answers `granted`.

It then registers the tag `baryodev-pwa-content` with `minInterval` set to `MinIntervalHours` in
milliseconds (at least 1 hour). Registration happens after everything else the client does, never
delays it, writes nothing to the console and sends nothing to the server.

The browser decides when the sync actually fires. Chromium weighs site engagement, so an app the
visitor rarely opens may never be woken, and `MinIntervalHours` is a floor, not a schedule. Chrome and
Edge on Android and desktop support it. Safari and Firefox do not, and ignore it: the rest of the
package is unaffected.

To turn it off, set `ContentSync:Enabled` to `false`. The client then looks for the tag on its next
load and unregisters it, so browsers that registered earlier stop being woken. It asks for no
permission. The service worker without the option has no handler and is unchanged.

All options, under `BaryoDev:Pwa:ServiceWorker:ContentSync`:

| Option | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `false` | Turns on the endpoint, the recording, the worker handler and the registration |
| `MinIntervalHours` | `24` | Shortest interval the client asks the browser to wait between syncs (at least 1) |
| `MaxPages` | `20` | Pages listed per answer and cached per run (1 to 50) |
| `MaxRequestsPerMinute` | `30` | Requests per caller to the endpoint before `429`; `0` turns the limit off |

The readiness check "Content sync" appears while the option is on and warns when `ServeAssets` is off,
because then this package serves neither the worker nor the client.

## Forms sync

`FormSync:Enabled` lets a visitor submit a form while offline. The page saves the values on the
device, and they are sent when the connection returns. It is off by default. With it off nothing
changes, both endpoints under `/umbraco/pwa/api/forms-sync` answer `404`, and the client deletes any
queue an earlier configuration left. The threat model for it is in
[THREAT-MODEL.md](THREAT-MODEL.md#forms-sync-endpoints-off-by-default).

**What it does.** When the browser reports no connection at the moment of a submit, the page cancels
the submit, saves the values and shows "Saved on this device. Not sent yet." Later the values are
sent to your handler.

**What it does not do.**

- Only single-step forms are queued. A form with a file input, a CAPTCHA (`data-sitekey`,
  reCAPTCHA, hCaptcha or a field with `captcha` in its name) or past its first step is left alone, and
  so is a form with `autocomplete="off"`. The first step of a multi-step form looks like a whole form,
  so do not list a multi-step form: it would be queued and sent to your handler after one step.
- An online submit is untouched. The form posts as it always did.
- Forms added to the page after it loads are not seen. The page looks at its forms once.

### Turning it on

```json
{
  "BaryoDev": { "Pwa": { "FormSync": {
    "Enabled": true,
    "FormIds": [ "6f1c2a9e-0d3b-4c57-9a41-2b8e5f7d3c10" ]
  } } }
}
```

| Option | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `false` | Turns on the endpoints, the worker replay and the page queue |
| `FormIds` | empty | The forms that may be queued, so none is until you list it. Each is the value of the form's hidden `FormId` input |
| `MaxAgeHours` | `72` | How long a saved submission is kept on the device (1 to 720) |
| `TokenLifetimeHours` | `72` | How long a submission token stays valid (1 to 720) |
| `MaxRequestsPerMinute` | `30` | Requests per address to the two endpoints before `429`. Both share the budget. `0` turns the limit off |

### The handler

The package registers no handler, so a site has to supply one. Until it does, the endpoint answers
`501` and a queued submission is never sent. The handler decides what happens to the values. The
example writes them through an interface the site supplies, `IEnquiryStore` here:

```csharp
using BaryoDev.Umbraco.Pwa.Models;
using BaryoDev.Umbraco.Pwa.Services;

public class EnquiryHandler(IEnquiryStore store) : IPwaFormSubmissionHandler
{
    public async Task<PwaFormSubmissionResult> SubmitAsync(
        PwaFormSubmission submission, CancellationToken cancellationToken)
    {
        var email = submission.Values.GetValueOrDefault("Email")?.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@'))
            return PwaFormSubmissionResult.Invalid(new Dictionary<string, string[]>
            {
                ["Email"] = ["Enter an email address."],
            });

        if (!await store.IsOpenAsync(cancellationToken))
            return PwaFormSubmissionResult.Rejected("We are not taking enquiries right now.");

        await store.SaveAsync(submission.FormId, submission.Values, cancellationToken);
        return PwaFormSubmissionResult.Accepted();
    }
}
```

Register it in a composer with `builder.Services.AddScoped<IPwaFormSubmissionHandler, EnquiryHandler>()`
or `AddTransient`. The values are public input, so validate them as you would a posted form. A site
that uses Umbraco Forms writes the record through whichever API its Forms version offers. This
package does not reference Forms.

`Invalid` and `Rejected` say nothing was saved. Return them rather than throwing.

### What the visitor sees

- Saved: "Saved on this device. Not sent yet."
- Sent: "Your earlier message was sent." An open page shows it when the background sync finishes,
  and the next page load that has that form shows it once more and removes the item.
- Not sent: "Your message was not sent." followed by a reason, and the form is filled in again with
  what they typed. The field errors from `Invalid` are listed under it, and your `Rejected` reason is
  shown as given, cut to 300 characters. Field errors are capped at 100 fields and 10 messages each, and
  each message is cut to 300 characters. Each saved or failed item has a "Discard" button.
- If the device cannot save it: "Could not save this on your device."

The reasons the package itself gives are "It could not be sent." (when the site answers 400, 403 or
415), "It was saved too long ago to be sent.", "This message expired
before it could be sent.", "We could not confirm your message arrived. Check before sending it
again.", "This form can no longer be sent from this device.", "The site could not take it. Please send
it again." and "The site did not accept it.". The strings are fixed English text and are not
configurable.

### Delivery guarantee

A submission is accepted at most once per key. The server claims the key before it calls your
handler, so a crash between the handler succeeding and the answer being sent can lose a submission and
can never duplicate one. The claim is released only when the handler returns `Invalid` or `Rejected`.

A failure after the claim is never retried with the same token. If the handler throws, returns
`null` or takes longer than 30 seconds, the endpoint answers `502`, the item is marked failed and
the visitor is asked to send it again. If the visitor's connection drops there is no answer to read:
the item stays pending with the claim kept, and the next replay shows it as unconfirmed ("We could not
confirm your message arrived. Check before sending it again."). The same message shows when an item
already sent once comes back with an expired token. A retry that might have saved twice is worse than
a message the visitor knows to resend.

The guarantee is per key. A resend after `502` uses a new token, so a handler that keeps running past
the 30 seconds and then saves can store the same message twice. Honour the cancellation token, and
stop before you save once it is cancelled.

### Privacy and shared devices

What is stored on the device, in IndexedDB under the name `pwa-forms`: the form id, the values the
visitor typed, a submission token once it has one, and timestamps. Nothing is sent anywhere until the
connection is back, and then only to your own site.

- **Never stored:** password fields, any field with `autocomplete="off"` on it or on an element around
  it, card fields (`cc-*`), one-time codes, new and current password fields, file inputs, fields
  whose name starts with `__`, and `ufprt`.
- **Sent items keep no values.** Once a submission is accepted its values are emptied, and the item
  is removed on the next page load.
- **Failed items keep their values**, so the form can be filled in again. They go when the visitor
  discards them, or a day after they failed. A submission still pending at `MaxAgeHours` fails then,
  so its day starts there. Deletion runs when the site is next opened or synced on that device, so a
  device that does neither keeps the values until it does.
- **A submission not sent within `MaxAgeHours`** is not sent. It is marked failed with its values
  kept, so the visitor learns it was never delivered.
- **Turning the feature off** deletes the whole queue on the next page load of each device. Until a
  device loads a page it keeps what it has.

The risk is a shared device. Someone who uses the same browser profile can see a pending item, and the
saved text sits on disk unencrypted until it is sent or expires. Lower `MaxAgeHours` to shorten that.
Do not list a form that collects anything you would not want left on a library computer.

### Security

The token is not authentication. Anyone can fetch one, so it bounds replay (one use, a lifetime, one
form) and does not stop a script posting to a listed form. It is weaker than antiforgery, which a
replay from a service worker cannot carry. Bot defence stays with your handler. Submissions must come
from the same origin, and the tokens rely on ASP.NET Core data protection, so a load-balanced site
needs a shared key ring.

A site behind a TLS-terminating proxy must enable forwarded headers and trust its proxy. The origin
check compares the `Origin` header with the request's own scheme and host, so without it every
visitor is refused. `UseForwardedHeaders` alone trusts only a loopback proxy. For any other address,
set `ForwardedHeaders` to `XForwardedFor | XForwardedProto` and add the proxy's address to
`KnownProxies` (or its range to `KnownIPNetworks`, which is `KnownNetworks` before .NET 10) in `ForwardedHeadersOptions`. The rate limit counts per address (per /64 for IPv6, kept in memory and never
stored), so without it every visitor also shares one budget.

### Browser support

Chromium browsers (Chrome and Edge, on Android and desktop) replay from background sync, so a
submission can be sent while the tab is closed. Safari and Firefox have no background sync, so the
page replays when it is open and the browser is online again. A closed tab there never retries.

### Readiness

The readiness check "Forms sync" appears while the option is on. It is advisory and never blocks
installability. It warns when no `IPwaFormSubmissionHandler` is registered, or when `FormIds` is
empty, and otherwise says how many forms are listed.

## An install page you can link to

A page whose only job is to get a visitor to install the app, so you can put its address in an
email or behind a QR code. The install gesture differs by browser and most visitors do not know it,
so the page detects the browser and shows only the steps that apply:

- Android and desktop Chromium: an Install button, enabled once the browser fires
  `beforeinstallprompt`, and the menu steps until then.
- iPhone and iPad Safari: Share, then Add to Home Screen. Other iOS browsers are told to open Safari.
- Any other browser: a line saying it cannot install the app.
- Already installed (`display-mode: standalone` or `navigator.standalone`): a line saying so.

The example is [`tests/TestSite/wwwroot/install.html`](tests/TestSite/wwwroot/install.html). It is
one file with inline CSS and JavaScript, no build step and no requests to other hosts, and a
browser test runs it in Chromium on every change.

To use it:

1. Copy the file to `wwwroot/install.html` in your site, or paste its `<style>`, markup and
   `<script>` into a content template. Edit the wording and the button colour.
2. Add the page to `InstallPrompt.HideOnPaths`, so the package's own banner does not appear on a
   page that is already about installing:

   ```jsonc
   "InstallPrompt": { "HideOnPaths": ["/umbraco", "/install.html"] }
   ```

   Setting the list replaces the default, so keep `/umbraco`. For a content template use that
   page's URL instead.
3. Link to `/install.html`.

It uses no absolute paths, so it works unchanged when the site is mounted under a path base.

## One site per install

The package serves one manifest from one options object to every hostname that reaches the
site, and install rows have no host column. An Umbraco with two sites on two hostnames shows one
manifest, one name and one icon set on both, and records every device in one table and one
dashboard. Multi-site is not supported.

## Using it with a decoupled front end

The report contract is identical to
[`@baryodev/pwa-kit`](https://github.com/BaryoDev/pwa-kit), so a Next.js or Nuxt front end talking
to Umbraco headless can use the npm package and post to the same endpoint:

```ts
import { reportPwaStatus } from "@baryodev/pwa-kit";

reportPwaStatus((report) =>
  fetch("https://cms.example.com/umbraco/pwa/api/report", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(report),
  }),
);
```

The dashboard does not care which client sent the report.

## Verified, not assumed

The integration tests run against a real Umbraco booting on SQLite, covering the migration, the
endpoints, the generated assets and the dashboard registration. CI runs that suite against these
Umbraco versions, because a version range in a csproj is a claim and this is the evidence for it:

| Umbraco | Runtime | Support | Versions CI tests |
| --- | --- | --- | --- |
| 16 | .NET 9 | standard-term | 16.0.0, 16.5.1 |
| 17 | .NET 10 | **current LTS**, into late 2027 | 17.0.0, 17.6.1 |
| 18 | .NET 10 | latest | 18.1.0 |

Each major is tested at the lowest version the package claims and at the newest one checked. The
versions in between are not run. The browser suite runs once, against 18.1.0, because the generated
JavaScript does not depend on the Umbraco version.

A release is published only when `ci.yml` has finished green on the tagged commit, so the matrix
above is what gates it. The publish job itself repeats the tests on 18.1.0 only.

Beyond that, the package was deployed to a live Umbraco 18 behind nginx and driven with a real
browser, which confirmed end to end:

| | |
| --- | --- |
| Service worker | registered at root scope, `https://.../sw.js` |
| Caching | shell populated; the backoffice stayed out of it after a live `/umbraco/` fetch |
| Install prompt | `beforeinstallprompt` fired and the banner rendered with a working Install button |
| Tracking | the visit reached the database, and a second visit incremented the page load count rather than adding a row |

## Requirements

Umbraco 16, 17 or 18. The package multi-targets .NET 9 and .NET 10 and NuGet picks the right one.

**Umbraco 15 is not supported.** It is the last major with the synchronous `MigrationBase`, which
16 replaced with `AsyncMigrationBase`. That break lands between 15 and 16 while the runtime break
lands between 16 and 17, so the two do not align and one assembly cannot span both. 15 is also
standard-term support and past its one-year window.

## Versions

From 1.0 this package follows semantic versioning across five public surfaces, not just the
assembly API: the configuration keys, the report contract, the database table and the generated
asset URLs are equally public, and breaking any of them breaks a site rather than a build.
[VERSIONING.md](VERSIONING.md) says what each covers, which test gates it, and which Umbraco
versions are supported.

## Contributing

Contributions are welcome, and the issue list is written to be picked up by someone who has never
seen this code. Every issue says what is wrong, why it matters and where to start, rather than
leaving you to work that out first.

Good places to begin:

- [Good first issues](https://github.com/BaryoDev/umbraco-pwa/issues?q=is%3Aissue+is%3Aopen+label%3A%22good+first+issue%22),
  which are genuinely small rather than nominally small.
- [#18](https://github.com/BaryoDev/umbraco-pwa/issues/18) needs no C# at all. The icons and logo
  here are developer placeholders and it shows, so a designer would move the needle further than
  another feature would.
- [#15](https://github.com/BaryoDev/umbraco-pwa/issues/15) and
  [#21](https://github.com/BaryoDev/umbraco-pwa/issues/21) are the roadmap, and they explain the
  reasoning rather than just listing features. Worth reading before picking anything up, and
  disagreeing with either of them on the issue is a useful contribution in itself.

Comment `/take` on an issue to assign yourself, or just say you are interested and we will sort it
out. Running the whole thing locally is one command, and [CONTRIBUTING.md](CONTRIBUTING.md) has
the rest.

There is a live demo at [dev-playground.baryo.dev](https://dev-playground.baryo.dev) if you would
rather see it work before checking anything out.

## Licence

MIT.
