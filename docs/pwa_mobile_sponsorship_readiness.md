# PWA, mobile and sponsorship readiness (#17)

This document defines the installable PWA contract, zero-private-cache offline
shell threat model, mobile and WCAG 2.1 AA accessibility audit evidence,
native-packaging feasibility analysis, and non-gating optional sponsorship
boundary for FamilyTree `0.1.0`.

Product version remains frozen at `0.1.0` and incremental production hosting
spend remains `$0`. No real family records, personal photos, payment forms,
paid cloud services, or store accounts are added. Static-file middleware wiring
in `src/FamilyTree.Web/Program.cs`, live browser service-worker registration,
native-store publication, and direct-donation activation remain separately
gated on M02 MVP acceptance (`#90`), M03 hosted-billing alignment (`#16`),
and explicit owner approval.

## Implemented foundation vs remaining gates

| Deliverable | Status in repo | Remaining activation gate |
|---|---|---|
| Standalone manifest + SVG/PNG icons | Implemented in [`manifest.webmanifest`](../src/FamilyTree.Web/wwwroot/manifest.webmanifest), [`familytree.svg`](../src/FamilyTree.Web/wwwroot/icons/familytree.svg), 192x192 and 512x512 PNG install icons derived from that SVG, and [`apple-touch-icon.png`](../src/FamilyTree.Web/wwwroot/icons/apple-touch-icon.png) (180x180 raster PNG for iOS Home Screen). `prefer_related_applications` is `false`; the manifest names no service worker, related application, protocol handler, share target, or payment handler | Wire static-file middleware in `src/FamilyTree.Web/Program.cs` and run cross-browser install tests; no shared Web/route edits in this slice |
| Landing-page manifest & mobile metadata | Linked declaratively in [`App.razor`](../src/FamilyTree.Web/Components/App.razor) (`manifest`, `theme-color`, `apple-mobile-web-app-*`, accessible `viewport`, `apple-touch-icon`) | Verify live HTTPS origin delivery after static-file serving is enabled |
| Audited zero-private-cache service worker | Implemented in [`sw.js`](../src/FamilyTree.Web/wwwroot/sw.js) with static allowlist and executable Node tests; never registered by the app | Live browser registration remains off until M02 MVP acceptance and owner approval |
| Mobile touch (>=44px) & WCAG 2.1 AA landing markup | Verified via automated markup and HTTP assertions in [`PwaSponsorshipAssertions.cs`](../tests/FamilyTree.Tests/PwaSponsorshipAssertions.cs) and [`PwaManifestAssertions.cs`](../tests/FamilyTree.Tests/PwaManifestAssertions.cs) | Manual assistive-technology and multi-viewport browser audit once authenticated tree UI lands |
| Non-gating optional sponsorship boundary | Enforced in [`SponsorshipBoundary.cs`](../src/FamilyTree.Web/SponsorshipBoundary.cs) and rendered in [`App.razor`](../src/FamilyTree.Web/Components/App.razor) (all channels disabled by default) | Both GitHub Sponsors in-product links and direct donations remain disabled (`RequiresOwnerApproval = true`) until M02 MVP acceptance (`#90`), M03 alignment (`#16`), and explicit owner approval |

## Zero-private-cache threat model

FamilyTree handles sensitive genealogical graphs, living-person details,
private photographs, OIDC session cookies, and anti-CSRF tokens. Shared
family tablets and mobile browsers create a high risk of offline data residue
if any private response is persisted on-device.

### Threat matrix and enforced controls (`src/FamilyTree.Web/wwwroot/sw.js`)

| Threat scenario | Attack or failure vector | Control enforced in `sw.js` | Residual risk / manual gate |
|---|---|---|---|
| Shared-device data leak after sign-out | Private HTML, `/api/*`, or `/private*` JSON stays in Cache Storage after a user leaves a shared device | Strict static allowlist (manifest, SVG, 192/512 PNGs, and Apple touch icon) only; dynamic HTML (`/`), `/api/*`, `/auth/*`, `/private*`, and `/demo/workbench` are network-only and never cached | Browser HTTP disk cache must also honor `Cache-Control: no-store` from private endpoints (already verified in `smoke-http.sh` and private route tests) |
| Redirected asset cache poisoning | A followed same-origin redirect on an allowlisted shell path returns a `200` `basic` response from an API or query-bearing URL | `precachePublicShell()` and `handlePublicShellFetch()` set `redirect: 'error'`; `isCacheableResponse()` rejects `response.redirected === true`, a missing URL, mismatched origin/pathname, query/fragment (including empty delimiters), and incorrect MIME for that asset | Verify web server static-asset routes return direct `200` responses without redirect chains |
| Stale access after membership revocation or family switch | Revoked member or switched family views previously cached records offline | `invalidateShellCache()` clears every cache on `FAMILYTREE_PURGE_CACHES`, `FAMILYTREE_SIGN_OUT`, `FAMILYTREE_REVOKE_SESSION`, `FAMILYTREE_SWITCH_FAMILY` same-origin messages and on sign-out fetch paths (`/auth/logout`, `/auth/signout`, `/private/signout`, `/signout`, `/logout`); a shared Web Lock coordinates active/installing workers, existing-cache checks prevent late repopulation, and cache writes time out after 2 seconds before cleanup | Client sign-out handler must post `FAMILYTREE_SIGN_OUT` once live SW registration is enabled; if Web Locks is absent, public caching is disabled and sign-out still purges; private responses are never cached |
| Authenticated or cookie-bearing response poisoning | Response carrying `WWW-Authenticate`, `Cache-Control: private` / `no-store` / `no-cache` / `must-revalidate`, `Pragma: no-cache`, `Vary: Cookie` / `Authorization` / `Proxy-Authorization` / `X-CSRF-TOKEN` / `*`, or `Set-Cookie` gets cached | `isCacheableResponse()` rejects non-`200`, redirected, non-`basic` (opaque/CORS/redirect), forbidden cache-directive, `WWW-Authenticate`, sensitive `Vary`, or non-allowlisted MIME responses before `cache.put()`; shell fetches force `credentials: 'omit'` | **Fetch Standard browser limitation:** browser `basic` responses strip `Set-Cookie` from Service Worker JS (`headers.has('set-cookie')` is always `false` in browsers). Therefore, primary protection is enforcing a cookie-free, non-personal static-asset HTTP contract server-side (verified in `PwaManifestAssertions.cs`) plus `credentials: 'omit'`, and ensuring reverse proxies never attach `Set-Cookie` or strip `Cache-Control: no-store` |
| Credentialed or tokenized URL caching | Requests carrying `Cookie`, `Authorization`, `Proxy-Authorization`, `X-CSRF-TOKEN`, `credentials: 'include'`, query strings (`?token=...`, `?q=...`), or fragments enter Cache Storage | `isCacheableRequest()` rejects non-`GET`, cross-origin, query/fragment-bearing, explicitly credentialed, or sensitive-header requests; shell fetches force `credentials: 'omit'` and `cache: 'no-store'` | The browser normally uses `credentials: 'same-origin'` for static requests; Service Worker cannot inspect implicit cookies, so it reissues accepted public requests with `omit` rather than caching the original response. Do not put secrets or personal identifiers in static asset paths |
| Navigation or document treated as a shell asset | A `navigate` or `document` request for an allowlisted icon is stored or replayed from Cache Storage | `isCacheableRequest()` rejects `mode: 'navigate'`, `destination: 'document'`, `cache: 'only-if-cached'`, and `cache: 'force-cache'`. The fetch handler does not call `respondWith` for those requests, so they stay network-only | Default `cors` image/script requests for the public allowlist remain cacheable. This does not register the worker |
| Trailing-dot prefix bypass | `/private./tree`, `/api./v1`, or `/auth./callback` escapes the blocked-prefix check and is cached | `isBlockedPath()` strips trailing dots from each path segment and reapplies the blocked prefixes. Malformed percent-encoding stays non-blocked and is also not allowlisted | Live browser path normalization still needs an HTTPS install test after registration is approved |
| Shared-cache origin variance | A response with `Vary: Origin` is reused on another origin or shared device | `hasSensitiveVaryHeader()` rejects `origin` in addition to `*`, `cookie`, `authorization`, `proxy-authorization`, and `x-csrf-token`. `Accept-Encoding` remains allowed | Server-side `Cache-Control: no-store` on private routes remains required |
| Offline mutation replay after revocation | Queued `POST`/`PUT`/`DELETE` mutations replay when connectivity returns after membership is revoked | Non-`GET` requests bypass the cache entirely; `sw.js` contains zero `BackgroundSync`, `PeriodicSync`, `IndexedDB`, `localStorage`, or `sessionStorage` usage | Maintain prohibition in security reviews for any future offline proposal |
| Version drift / stale shell | Old cache buckets remain after app upgrades | `activate` event calls `purgeStaleCaches()` deleting every cache other than `familytree-public-shell-v0.1.0-2` | Bump cache key suffix whenever static shell assets change; product version remains `0.1.0` |

Never place private media, user exports, or family fixtures in `wwwroot`; use
protected, authorized server storage per the existing media boundary.

The executable C# `PwaManifestAssertions` runs the service-worker assertions
automatically in `FamilyTree.Tests` (including stable `build-test`). The C#
runner collects scoped `sw.js` LCOV, fails closed on a missing or inconsistent
report, and enforces `>=95%` measured lines and `>=90%` measured branches.
Install Node.js 20+ on `PATH` for that test suite; no npm packages or live
browser registration are required. The standalone Node invocation is also supported:

```sh
node --test tests/FamilyTree.Tests/pwa-service-worker.test.cjs
```

The tests execute the real worker functions and event handlers with a fake
Cache Storage and controlled fetches. They cover rejection, MIME-to-path
binding, precache and cache hits, cache-purge races, same-origin message
purges, and network-only private routes. They do **not** replace installation
or offline acceptance on a real HTTPS origin.

## Mobile touch target (>=44px) and WCAG 2.1 AA accessibility audit

Automated markup and rendered-HTML assertions verify the structural controls
on the landing page (`App.razor`) and existing fictional explorer (`/demo`).
Manual screen-reader and real-device browser verification remains a required
exit gate once the full authenticated private family-tree UI is complete.

| Criterion | Standard | Audit requirement | Automated evidence (`App.razor` / `manifest.webmanifest`) | Manual browser gate |
|---|---|---|---|---|
| Page language | WCAG 2.1 AA 3.1.1 | Document declares primary language | `<html lang="en">` and manifest `"lang": "en"`, `"dir": "ltr"` verified | Confirm localized strings when i18n is introduced |
| Viewport & zoom | WCAG 2.1 AA 1.4.4, 1.4.10 | Support 200% zoom and reflow at 320 CSS px without horizontal scroll | `width=device-width, initial-scale=1, viewport-fit=cover`; forbids `user-scalable=no` and `maximum-scale=1`; responsive `max-width: 56rem` + `overflow-wrap: break-word` | Verify 320px portrait, 200% browser zoom, and landscape on iOS Safari & Android Chrome |
| Orientation | WCAG 2.1 AA 1.3.4 | Do not lock screen orientation | Manifest `"orientation": "any"` verified | Test portrait and landscape rotation on phone and tablet |
| Color contrast | WCAG 2.1 AA 1.4.3 | >=4.5:1 normal text, >=3:1 large text/UI components | `#111827` on `#ffffff` (17.7:1), `#1f5d43` on `#ffffff` (7.76:1), `#144530` on `#f9fafb` (10.3:1), `#ffffff` on `#1f5d43` (7.76:1) | Re-verify dark mode / high-contrast OS themes when added |
| Touch target size | WCAG 2.1 AAA 2.5.5 / 2.2 AA 2.5.8 | Interactive controls >=44x44 CSS px on mobile touchscreens | `.action-link` and `.support-link` enforce `min-height: 44px; min-width: 44px;` with `gap: 0.75rem` | Measure rendered bounding boxes on touch devices across all private-tree controls |
| Landmarks & bypass blocks | WCAG 2.1 AA 1.3.1, 2.4.1 | Semantic landmarks and skip-to-main navigation | Skip link (`#main-content`), `<main id="main-content">`, `<nav aria-label="Primary">`, `<section aria-labelledby="sponsorship-heading">`, `h1` -> `h2`, decorative icon marked `aria-hidden="true"` | Verify landmark navigation in NVDA, VoiceOver, and TalkBack |
| Keyboard focus visibility | WCAG 2.1 AA 2.1.1, 2.4.7 | Full keyboard operability with high-visibility focus ring | `:focus-visible { outline: 3px solid #185abc; outline-offset: 3px; }`; `/demo` keeps keyboard table alternative to pan/zoom SVG | Keyboard-only traversal of private tree, dialogs, and sign-out |
| Motion sensitivity | WCAG 2.1 AAA 2.3.3 | Respect OS reduced-motion preference | `@media (prefers-reduced-motion: reduce)` disables animations/transitions | Confirm no forced smooth-scroll or pan animations on future tree views |

## Installation test gates

Before enabling live browser installation in production, verify on supported
mobile (iOS Safari, Android Chrome) and desktop (Edge, Chrome) browsers:

1. `/manifest.webmanifest`, `/icons/familytree.svg`, `/icons/familytree-192.png`,
   `/icons/familytree-512.png`, `/icons/apple-touch-icon.png`, and `/sw.js`
   load from the intended HTTPS origin with `application/manifest+json`,
   `image/svg+xml`, `image/png`, and `text/javascript` content types. The
   manifest's 192x192 and 512x512 PNGs provide explicit install icon sizes;
   the 180x180 PNG is the separate iOS Home Screen link.
2. Installing and launching opens `/` in `standalone` display; uninstalling and
   reinstalling leave zero cached private family data.
3. Offline navigation fails closed for `/private*`, `/api/*`, and `/auth/*`
   with zero queued mutations and zero stale personal records; online retry and
   revoked sessions remain fail-closed. The executable synthetic host in
   `PwaManifestAssertions` returns `no-store` denials for those paths and is
   not production `Program.cs` delivery. Live HTTPS browser verification
   remains outstanding.
4. Keyboard, touch (>=44px), 320px/200%-zoom reflow, and screen-reader checks
   pass inside the installed standalone window.

## Native-packaging feasibility study ($0 cost analysis)

FamilyTree's binding policy requires **$0 incremental hosting and distribution
cost** unless the owner explicitly approves a budget exception (see
[`cost_policy.md`](./cost_policy.md)). The table below compares a
standards-based PWA against three native packaging options.

| Option | Architecture & .NET 11 fit | Privacy & OIDC security posture | Accessibility & touch | Update & revocation speed | Engineering maintenance | Incremental $0 cost analysis |
|---|---|---|---|---|---|---|
| **Standards-based PWA (Recommended baseline)** | Direct fit for server-rendered ASP.NET Core / Razor Components; zero separate client codebase | Full browser-native OIDC/cookie isolation; audited static-only `sw.js` enforces zero-private-cache | Native browser screen readers, zoom, dynamic text, and WCAG HTML semantics | Instant server rollout; immediate session revocation without store review | Lowest (single web codebase) | **$0** — no app-store developer fees, no signing certificates, no paid macOS CI runners |
| **Android Trusted Web Activity (TWA / Bubblewrap)** | Thin Android wrapper launching Chrome Custom Tab over the HTTPS PWA; requires Digital Asset Links (`/.well-known/assetlinks.json`) | Inherits Chrome cookie jar and HTTPS OIDC flows; no embedded WebView credential risks | Inherits Chrome + Android TalkBack accessibility directly | Web content updates instantly; Android wrapper updates require Play review | Low-medium (Android keystore lifecycle, Play policy compliance, assetlinks upkeep) | **Exceeds $0** — Google Play Console registration costs **$25 one-time**; Android-only (does not cover iOS) |
| **Capacitor (Hybrid WebView shell)** | Node.js/TypeScript wrapper hosting WKWebView (iOS) and Android WebView around static bundle or remote origin | Higher risk: WebView cookie/OIDC quirks require native system-browser (`ASWebAuthenticationSession` / Custom Tabs) plugins plus custom deep-link callback security review | WebView accessibility quirks across iOS/Android require extra device testing | Store review required for native plugin/shell updates; remote-origin wrappers face Apple App Store guideline 4.2 scrutiny | Medium-high (Node/Xcode/Gradle toolchains, plugin upgrades, dual-store releases) | **Exceeds $0** — Apple Developer Program **$99/year** + Google Play **$25** + macOS signing/build infrastructure |
| **.NET MAUI (Hybrid/Native shell)** | Native C#/.NET 11 ecosystem alignment (Blazor Hybrid or native UI) | Must implement native secure token storage, system-browser OIDC (`WebAuthenticator`), and explicit local-cache wipe on sign-out/revocation | Native platform accessibility APIs, but requires separate UI/automation parity tests for iOS and Android | Every binary/UI update goes through Apple/Google store review | Highest (separate mobile project, platform SDKs, dual-store maintenance) | **Exceeds $0** — Apple Developer Program **$99/year** + Google Play **$25** + macOS build/signing capacity |

### Feasibility recommendation

- **Adopt the standards-based PWA as the M04 mobile delivery baseline.** It
  preserves the `$0` cost boundary, instant revocation, single `.NET 11` web
  codebase, and strict zero-private-cache security posture.
- **Defer TWA, Capacitor, and .NET MAUI** until (a) M02 private-family MVP
  acceptance (`#90`) and real mobile usage prove a concrete native capability
  gap (such as platform push notifications or store discoverability) and (b)
  the owner explicitly approves the `$25` Google Play and/or `$99/year` Apple
  Developer Program fees plus ongoing signing/release maintenance.
- **This work adds no native project, mobile package, store account, or paid
  build runner.**

## Sponsorship disclosures, receipts, and hosted billing boundaries

Optional sponsorship supports open-source sustainability while remaining
architecturally isolated from family privacy and authorization.

### Architectural non-gating enforcement (`src/FamilyTree.Web/SponsorshipBoundary.cs`)

- `SponsorshipNonGatingAuthorization` wraps server-side `IFamilyAuthorization`
  and delegates `CanSeePersonAsync` and `CanSeeRelationshipAsync` strictly to
  the underlying membership/branch grants, ignoring `SponsorshipStatus`.
- `SponsorshipBoundary.AssertNonGatingPersonAccessAsync` and
  `AssertNonGatingRelationshipAccessAsync` assert runtime equivalence between
  baseline server-side authorization and sponsor-wrapped authorization, failing
  closed (`InvalidOperationException`) on any divergence.
- `SponsorshipBoundary.CanReadFieldIgnoringSponsorship` and
  `SponsorshipBoundary.EvaluateQuotaIgnoringSponsorship` guarantee that
  sponsorship tiers (`None`, `Supporter`, `Sustainer`, `Patron`) never unlock
  restricted `ProfileField` values (such as `BirthDate`, `Contact`,
  `Photograph`, or `MinorDetails`) and never expand quotas or bypass human
  review.
- `SponsorshipBoundary.AssertNonGatingSearchAsync` calls
  `AuthorizedFamilyQuery.SearchAsync` and `GetAsync` and ignores tier,
  provider, and receipt. A patron and a non-sponsor receive the same
  fictional results; an outsider patron cannot discover an ungranted person.
  `GedcomAuthorizedExporter` has no sponsorship parameter. This lane does not
  add an export wrapper or a payment API.

### Channel policy, disclosures, and hosted billing rules

1. **GitHub Sponsors (disabled in-product by default; metadata in [`.github/FUNDING.yml`](../.github/FUNDING.yml)):**
   `SponsorshipBoundary.DefaultPolicy` keeps in-product GitHub Sponsors links
   disabled (`Enabled = false`, `RequiresOwnerApproval = true`) until M02
   acceptance (`#90`), M03 alignment (`#16`), and explicit owner approval;
   repository funding metadata alone does not activate in-product links. Its
   configured target (`https://github.com/sponsors/cyrusjamula`) is validated
   by `SponsorshipChannel.Create` to require HTTPS on `github.com/sponsors/<account>`
   (default port, a real GitHub login, optional extra path only after that
   account), no embedded credentials, no local app host (`localhost`,
   `127.0.0.1`, `::1`, `*.local`), no `/api`, `/auth`, `/private`, `/signout`,
   or `/logout` path, and no family/identity/credential query, fragment, or
   path segment. Trailing-dot segment bypasses are rejected. The product path
   token `familytree` remains allowed. Provider name and receipt reference,
   when present, are at most 80 characters and cannot carry those identifiers,
   an email address, or a 13-digit payment run. When explicitly
   approved and enabled, `App.razor` renders the external link with
   `rel="noopener noreferrer"`.
2. **Direct donations (disabled by default):**
   `SponsorshipBoundary.DefaultPolicy` keeps `DirectDonation` disabled
   (`Enabled = false`, `RequiresOwnerApproval = true`, `HostedUrl = null`).
   `SponsorshipChannel.Create` fails closed if code attempts to enable a
   channel while `RequiresOwnerApproval` is `true` or without an HTTPS hosted
   provider URL. Before activating any direct-donation provider, the owner must
   explicitly approve the hosted provider, transaction fees, jurisdictional
   legal/tax posture, refund handling, receipt responsibility, and `$0`
   incremental hosting compliance.
3. **Hosted billing and receipt boundary:**
   - FamilyTree renders **zero** payment forms (`HasPaymentCollectionForm == false`),
     collects **zero** card or bank credentials (`CollectsPaymentCredentials == false`),
     and stores **zero** billing or customer PII.
   - All payment processing, recurring billing management, refunds, and
     platform receipts are issued solely by the external hosted provider
     (for example, GitHub).
   - FamilyTree makes **no** tax-deductibility claims
     (`ClaimsTaxDeductibility == false`) and never generates tax receipts.
   - Disclosures rendered in [`App.razor`](../src/FamilyTree.Web/Components/App.razor)
     state the recipient, voluntary purpose, non-gating privacy guarantee,
     hosted receipt/refund ownership, and warning never to include real family
     names or credentials in sponsorship notes or public acknowledgments.

