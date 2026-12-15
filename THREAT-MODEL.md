# Threat model

What this package trusts, what it does not, and where the boundaries between those are. Written so
a security review has something to scope from, and so a change that quietly moves a boundary is
visible as a change to this file.

Current as of the 1.0 hardening pass. `SECURITY.md` states the promises; this says how they are
held and where they are thin.

## What it adds to a site

Eight routes, and nothing else reachable from outside.

| route | who can reach it |
| --- | --- |
| `POST /umbraco/pwa/api/report` | anyone, by necessity |
| `GET /umbraco/pwa/api/changes` | anyone, only when `ContentSync:Enabled` (404 otherwise) |
| `GET /manifest.webmanifest` | anyone |
| `GET /sw.js` | anyone |
| `GET /baryodev-pwa.js` | anyone |
| `GET /umbraco/management/api/v1/baryodev/pwa/summary` | Settings section |
| `GET .../baryodev/pwa/installs` | Settings section |
| `GET .../baryodev/pwa/readiness` | Settings section |

Plus two tables, `BaryoDevPwaInstall` and `BaryoDevPwaContentChange` (a node key and a publish time,
used only while `ContentSync` is on), in the site owner's own database, and one piece of middleware
that adds a response header.

A third table, `BaryoDevPwaSyncKey`, exists for a form-sync feature that is not yet reachable. It
holds a SHA-256 hash of a key the browser generated and an expiry time, and nothing else: no
submitted values, no device id, no form id. It identifies no visitor, and a daily job deletes rows
once they expire.

## Assets

**The install table.** Every browser that has ever loaded the site, if `TrackInstalls` is on. It
holds no address, no user agent, no name and no location, so it cannot answer "who visited". It can
answer "how many, on what platform, how often", and that is the whole point of it.

**The administrator's browser session.** The dashboard renders values that arrived from an
anonymous endpoint. That is a stored-XSS path and it is the highest-value target here.

**The site's own network.** The readiness check makes an outbound request to an address from
configuration. Left ungoverned that is a way to ask the server what it can reach.

**Visitors' cached pages.** Cache Storage belongs to the browser profile, not the visitor, so
anything cached while one person was signed in is readable by whoever uses that browser next.
The content sync in the worker (off by default) fetches pages with credentials omitted, so it
never stores a signed-in variant, and caches only what a navigation would cache: the same
status, `Cache-Control`, `Vary` and redirect rules, the same skipped paths, and a size budget.
Registering the sync from the client sends nothing to the server: it is a call to the browser. The
requests come later, from the worker: it asks the changes endpoint, then fetches each listed page,
all same origin and without credentials.

## Actors

- **An anonymous visitor.** Can reach the report endpoint and the three generated assets. Assumed
  hostile and assumed scripted.
- **A signed-in member,** or anyone signed in by any scheme the site uses. Same reach, plus
  whatever the site gives them.
- **A backoffice user without Settings access.** An editor. Signed in, so past Umbraco's own guard
  on the management API, and stopped only by this package's policy.
- **A backoffice user with Settings access.** Trusted to read the dashboard. Not assumed to be an
  infrastructure operator, which matters for the outbound probe.
- **Whoever configures the site.** Trusted. If they can edit `appsettings.json` they can usually
  open a shell, so config is not a boundary.

## The five boundaries

### 1. Anonymous visitor to the report endpoint

Everything in the body is hostile input.

Enforced: the request body is capped at 4KB before it is parsed. `deviceId` must match a browser
id shape and is cut to 100 characters. `platform` and `displayMode` are checked against known
sets. Reports are rate limited per caller address. Every well-formed report answers `202` with no
body whatever became of it, so the endpoint cannot be used as an oracle for which device ids exist.
A malformed request is rejected on shape alone (`400`, `415`, `413`), which says nothing about
what is stored.

Not enforced: nothing proves a report is genuine. Anyone can post plausible ones and inflate the
numbers. That is accepted: the data is adoption telemetry, not a ledger, and the alternative is
identifying visitors, which the package refuses to do.

Also not enforced: a known device id costs one UPDATE and a novel one an UPDATE plus an INSERT, so
there is a weak timing difference between them. Left alone deliberately. Knowing an id in the first
place means holding the browser that generated it, which is not an attacker who needs the oracle.

The rate limit partitions on the caller's address (the /64 prefix for IPv6, the full address for
IPv4, and an IPv4-mapped IPv6 address counts as IPv4), so every visitor behind one proxy shares a
budget. The address is used and never stored.

### 2. Stored value to the administrator's browser

`deviceId` arrives from boundary 1, is stored, and is rendered into the dashboard.

Enforced on the way in: the character set check, which makes a value that could open a tag or an
attribute impossible to store. Enforced on the way out: every interpolated value goes through
`escapeHtml`. Both halves, and the browser test for the dashboard renders hostile values and
asserts no element and no handler is created.

Thin: the dashboard builds markup with `innerHTML`. That is safe only because every interpolation
is escaped, and it is one careless template literal away from not being.

### 3. Site configuration to an outbound request

The readiness check fetches a configured absolute icon URL, on every application start and whenever
the dashboard is opened.

Enforced: the connection is refused unless the resolved address is on the public internet.
Loopback, private, link-local including cloud metadata, carrier-grade NAT, their IPv6 equivalents,
IPv4-mapped and NAT64 forms are all blocked. The check runs in the connect callback, so it covers
every redirect hop and validates the address that is then dialled. Redirects are capped at three
and the request times out after five seconds. The failure detail is a fixed set of reasons rather
than the exception.

Not enforced: nothing stops a site owner pointing the probe at a public host that is slow. The
timeout bounds it.

Worth knowing: this is the only outbound request the package makes, and using a site-relative icon
path removes it entirely.

### 4. One visitor's session to the next person on the device

Cache Storage is shared by everyone who uses the browser profile.

Enforced: a response rendered while any identity on the request is authenticated is marked
`Cache-Control: private`, and the service worker declines to store it. Every identity is checked,
not just the first, which is what makes preview safe: Umbraco appends the backoffice identity
behind the framework's anonymous one, so a draft render would otherwise read as anonymous and be
cached under the published URL.

`SkipPaths` excludes the backoffice by default. Paths are compared case-insensitively and after
percent-decoding, matching how ASP.NET routes, so `/Umbraco/` and `/%75mbraco/` are excluded too.

Not enforced: content gated in code that does not sign the visitor in. Nothing can infer that those
pages are private. The site owner has to list them in `SkipPaths`, and a readiness check warns when
the setting is off and nothing has been excluded.

Also not enforced: the package does not ask Umbraco whether a path is protected. A member reading
protected content is signed in, so the rule above already covers them, and Umbraco redirects an
unauthenticated visitor to a login page before the response is rendered. An earlier version claimed
to check this and did not: it passed a URL path where the service wanted a comma-separated node id
path, so the check never fired. See #117.

### 5. An editor-chosen page, cached for every visitor

The offline page picked in the Settings section is stored in every visitor's browser, signed in or
not, so a page that should not be public must never be chosen or stay chosen.

Enforced: the page must exist, not be in the recycle bin, not be protected by Umbraco public access
on itself or any ancestor, and have a published URL. The same checks run when the choice is saved
and on every options rebuild. A rebuild is triggered by content publish, unpublish, move, trash and
delete notifications, by public access saved and deleted notifications for the page or an ancestor,
and on other servers by the settings cache refresher, each followed by a second rebuild a moment
later in case Umbraco's caches were behind. Domain and language saved and deleted notifications
rebuild too. A page that fails goes back to the configured fallback, and a failed lookup is retried
once. The worker stores the page only if its fetch ends on the same path, so a redirect to a
sign-in page is never cached. The worker carries a keyed hash of the page's update date, made with a
random secret kept in the stored settings row and never returned or logged. Someone reading
`/sw.js` can learn that the page changed, and nothing about when. A page that is refused at install
(protected, unpublished or moved away) has its old copy deleted from the cache.

Thin spot: protection applied by means that raise no notification, such as a direct database edit,
is noticed at the next rebuild (a restart or any change to the page), not at once. Only Settings
section users, who are administrators, can choose the page.

### Forms sync endpoints (off by default)

`GET /umbraco/pwa/api/forms-sync/token?form={id}` and `POST /umbraco/pwa/api/forms-sync`. Both answer
`404` unless `FormSync:Enabled` is set, and the token endpoint answers `404` for a form id that is
not in `FormSync:FormIds`. The package registers no handler: the site's own
`IPwaFormSubmissionHandler` decides how a submission enters its form system, and without one the
POST answers `501` and claims nothing.

What they accept. The token endpoint takes a form id and returns a sealed token (form id and a
server generated 128 bit key, protected with ASP.NET Core data protection and time limited) plus the
key. The POST takes JSON with that token and the values, and only from the same origin (`Origin`, or
`Sec-Fetch-Site` when there is no `Origin`). The body is read with a bound of 64KB, at most 100
fields, names up to 200 characters, values up to 20,000 characters and 50 values per field.
Everything in it is public input for the handler to validate. Both endpoints share one per caller
rate limit, `FormSync:MaxRequestsPerMinute` (30, zero turns it off).

What the token is not. It does not authenticate a person. Anyone can fetch one, so it bounds replay
(one use per token, a lifetime, a fixed form) and does not stop a determined script posting to a
listed form. That is weaker than antiforgery, which a replay from a service worker cannot carry.
Bot defence stays with the site and its handler. Tokens depend on the data protection key ring, so
on a load balanced site every node must share it, and a token fails as expired when the ring
changes.

Claim first. The key is hashed (SHA-256) and claimed before the handler runs, so a crash between
the handler succeeding and the response being sent can lose a submission but never duplicate one.
At most once per key; a failure after the claim is not retried with the same token. The key is
released only when the handler explicitly answers invalid or rejected, which says nothing was saved.
A handler that throws, returns null or times out (the request ends at 30 seconds even if the handler
ignores its cancellation token) keeps the claim. The endpoint answers `502` and the item is failed,
so the visitor submits again with a new token. A request the client aborts gets no answer: the item
stays pending with the claim kept, and the next replay shows it as unconfirmed.

Replay bound. A token whose submission was answered invalid or rejected can be submitted again
until it expires, bounded by the rate limit.

Proxies. The origin check compares `Origin` with the request's scheme and host, and the rate limit
partitions by the remote address. A site behind a TLS-terminating proxy must enable forwarded
headers (`UseForwardedHeaders`), or every visitor is refused and every visitor shares one address
and one budget. A refused origin is logged at Information with a fixed message and no visitor data,
at most once a minute.

What is stored: the key hash and its expiry, nothing else, swept daily. Submitted values are passed
to the handler and are never logged or written by this package, and neither is the key. A failure
is logged with the form id and the exception type only.

## Out of scope

Umbraco's own security. A site owner who has misconfigured public access, or an administrator
account that is compromised, is not something this package can compensate for.

The site's TLS, its hosting, and its other packages.

`RetentionDays` defaults to zero, meaning keep everything, so an upgrade never deletes rows on its
own. 400 is the recommended value, which bounds table growth. The window is a data-retention
decision for the site owner under their own lawful basis.

## Known thin spots

These are the honest answers to "where would you attack it", and each is either filed or explained.

1. **A backoffice user without Settings access has never been tested against the read side.** The
   anonymous case is covered, but that passes because Umbraco guards the whole management API
   surface, not because of this package's policy. Filed as #104. This is the first place to look.
2. **The dashboard's `innerHTML` construction.** Correct today, structurally fragile.
3. **Cached assets are only as current as their last revalidation.** Plain assets are
   stale-while-revalidate since #32, so a changed file reaches a visitor one view late.
4. **No penetration test has been run.** For a package with no measurable install base a paid
   engagement is not proportionate, and a timeboxed test against this document is. When one
   happens, its scope and date go here; the absence of a result is not a claim that there is
   nothing to find.

## Reporting

Not here. `SECURITY.md` has the private route.
