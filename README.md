# Cms.Studio (.NET 10)

A standalone, lightweight English blog / CMS built for **SEO and AI (ChatGPT, etc.) ingestion**.
Combines nopCommerce's multi-database & admin management strengths with Masuit.MyBlogs' clean blogging features — without the e-commerce core.

## Features

- **Writing**: Vditor Markdown editor (self-hosted, no CDN) with toolbar, split / WYSIWYG / preview modes,
  outline, fullscreen and **drag & drop / paste image upload**; draft/published status, pin to top, summary, cover image
- **Homepage images**: hero section (1 large + 2 small featured posts) and per-post thumbnails;
  the cover is the post's cover URL, falling back to the first image in the Markdown body (masuit.blog-style)
- **Comments** (masuit.blog-style): guests leave a nick name, email and comment; a 6-digit **verification code**
  is e-mailed to the address and must be submitted with the comment. Codes are valid 24h, single use, re-send
  throttled to 2 min. Comments land as **pending** and are published from the admin area after approval.
  Threaded one level (reply). Duplicate comments are rejected within a 5-minute window.
- **Multi-database** (nopCommerce-style provider selection): SQL Server / MySQL / PostgreSQL / SQLite, switched in `appsettings.json`
- **SEO**: clean slug URLs, canonical (absolute URL), Open Graph / Twitter Card, JSON-LD `BlogPosting`, `sitemap.xml`, `robots.txt`, RSS, automatic 301 on slug change
- **AI ingestion**: `llms.txt` (structured site index following the [llmstxt.org](https://llmstxt.org) spec — H1 summary + curated link sections), `llms-full.txt` (full-text Markdown mirror), raw Markdown at `/blog/{slug}.md`
- **Agent discoverability**: ARD / AI-Catalog manifest at `/.well-known/ai-catalog.json` (also `/.well-known/ard.json`, linked via `rel="ai-catalog"`) listing the site's agentic resources for Lighthouse's Agent Discoverability audit and ARD registries; public OpenAPI 3.0 spec at `/openapi.json`. All discovery documents are pre-warmed at startup, cached and time-budgeted — they always answer quickly with a valid document (H1 included) even when the database is slow, so crawler audits never time out or see a 5xx. They stay in sync with the site automatically: every program start re-warms them from the current content, and any post or settings change drops the cached copies at once so the next fetch rebuilds them (mid-build changes are caught by a generation counter so a stale result is never cached)
- **Rankings**: Daily / Weekly / Monthly top lists (from per-day view stats); mobile entries live in the navigation bar
- **Visitor analytics**: every page request is recorded (IP, User-Agent, device / browser / OS, path, referrer);
  the admin dashboard shows a 30-day visitor curve where **the same IP on the same day counts once**,
  plus PV/UV counters, device/browser/OS distributions and top IPs
- **Admin**: dashboard (stat cards + 30-day trend + monthly Top 10), posts / categories / series / tags / settings

## Quick start

```bash
cd Cms.Studio   # repository root
dotnet run --project Cms.Studio.Web
```

The database is created and seeded with sample data on first run.
Admin area: `/admin/login` (default `admin` / `change-me` — change the password on the settings page
immediately). The admin path is never linked from public pages and is kept out of sitemap.xml / search indexes.

## Comment verification e-mail

`appsettings.json` → `Smtp` (Host / Port / UserName / Password / From / EnableSsl).
With `Host` left empty and the `Development` environment, the verification code is shown directly on the
page instead of being e-mailed — handy for local testing. In production, configure SMTP so codes are delivered.

Comment moderation: admin console → Comments (Pending / All, Approve / Delete).

## Article API (for AI agents / automations)

Publish articles without the admin UI. The token is on the admin settings page (Settings → API access);
send it as `Authorization: Bearer *** or `X-Api-Key: *** 60 req/min).

| Endpoint | Description |
|---|---|
| `GET /api/catalog` | categories / tags / series (ids and names) |
| `GET /api/posts?keyword=&status=draft\|published&page=&pageSize=` | list articles |
| `GET /api/posts/{idOrSlug}` | one article incl. its Markdown body |
| `POST /api/posts` | create (status defaults to **published**) |
| `PUT /api/posts/{id}` | partial update (omitted fields keep their values) |
| `POST /api/images` | upload an image (multipart, field `file`) → URL + Markdown snippet |
| `POST /api/images/base64` | upload from base64 (`{"fileName":"a.png","dataBase64":"…"}`) |

### Images in API-posted articles

- **Self-hosted**: upload first with `POST /api/images` (or `/api/images/base64`), then write the
  returned `markdown` straight into `contentMd` — e.g. `![cover](/uploads/2026/10/…jpg)`.
  The response also carries `absoluteUrl` and an `html` snippet. The renderer lazy-loads all
  body images automatically (`loading="lazy" decoding="async"`), and uploads get long-lived
  cache headers (GUID names, `max-age=1y immutable`).
- **External**: hot-linking someone else's image URL in Markdown works as-is
  (`![alt](https://other-site/pic.jpg)`) — no upload needed, but that image's availability
  and speed are up to the other site.
- Upload validation mirrors the admin editor: jpg/jpeg/png/gif/webp/avif/bmp only, ≤ 10 MB,
  magic-byte sniffed (a text file renamed to .png is rejected), random GUID file names, and
  SVG/HTML can never be uploaded so images can't carry scripts.

`POST /api/posts` body (JSON):

```jsonc
{
  "title": "My article",                    // required, <= 200 chars
  "contentMd": "# Heading\n\nMarkdown…",     // required
  "slug": "my-article",                     // optional, generated from the title
  "summary": "Short summary",               // optional, derived from the body
  "status": "published",                    // or "draft"
  "categoryName": "AI Notes",               // or categoryId — new names are created
  "tags": ["ai", "agents"],                 // created automatically when new
  "seriesIds": [1],                         // optional, must exist
  "coverImageUrl": "https://…/cover.jpg",
  "authorName": "AI Writer",
  "metaTitle": "…", "metaDescription": "…",
  "isFixedTop": false,
  "publishedOnUtc": "2026-10-15T10:00:00Z"   // defaults to now when publishing
}
```

Example:

```bash
curl -X POST https://your-site/api/posts \
  -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \
  -d '{"title":"Hello","contentMd":"# Hello","categoryName":"News"}'
# -> 201 {"id":6,"slug":"hello","url":"https://your-site/blog/hello", …}
```

Errors return JSON `{"error": "…"}` with 400 / 401 / 404; the response of a successful
create/update includes the final slug and public URL. Rotating the token on the settings page
invalidates the old one immediately.

## Security hardening

- **Admin path stays out of sight** — `/admin` is the console entrance, but no public page links to it,
  sitemap.xml never lists it and `robots.txt` disallows it so search engines keep it out of the index.
- **Password** — change `change-me` on the settings page; it is stored as a PBKDF2-SHA256 hash
  (`AdminPasswordHash` setting, or `AdminAccount:PasswordHash` in config). Login uses timing-safe
  comparison and is rate-limited (10/min per IP) with generic error messages.
- **Rate limiting** — login 10/min, comments + verification codes 10/10min, search 30/min,
  feedback voting 20/min, global ceiling 300/min per IP (429 when exceeded).
- **Search & comments** — search terms are capped at 120 chars and LIKE wildcards (`%`, `_`) are
  escaped so the search box cannot trigger unbounded scans; comments are length-capped, control
  characters are stripped and output is HTML-encoded (no script injection through either entry).
  Verification codes are CSPRNG-generated, expire after 24h, are single-use and burn after 5 wrong guesses.
- **HTTP hardening** — CSP, `X-Content-Type-Options`, `X-Frame-Options`, `Referrer-Policy`,
  `Permissions-Policy` on every response; HSTS over HTTPS; optional `Security:ForceHttps` redirect;
  16 MB request-body ceiling; cookies are HttpOnly (+ SameSite, Secure-by-scheme).
- **Uploads** — admin-only, extension allow-list + magic-byte sniffing (no SVG/HTML uploads).

## Performance

- **List images** (masuit-style): list cards and hero side cards reuse the post cover / first image
  with `loading="lazy" decoding="async"` — nothing below the fold is fetched, and the browser
  scales the image via CSS. Post detail pages load the original images.
- **Query caching** (masuit `.Cacheable()`-style): every public listing page (feed / category / tag /
  series / archive / search) is cached per page for 60 s — clicking "next page" is instant — and
  any post/feedback change evicts the cache immediately. Header nav + latest post are cached 2 min,
  rss / sitemap / llms.txt / llms-full.txt 10 min, admin dashboard stats 60 s.
- **Response compression**: brotli + gzip for all text payloads (HTML/CSS/JS/XML/JSON/Markdown).
- **Static caching**: `/uploads/*` served `max-age=31536000, immutable` (GUID file names),
  css/js/vendor `max-age=604800`.
- **Visit analytics** writes are queued in memory and batch-inserted in the background — responses
  never wait on the tracking INSERT.
- **Brand & logo** (Settings → Brand & logo): upload a header logo image and edit the brand text
  shown next to it (both the public header and the admin console).

Recommended for production:

1. Change the default password immediately.
2. Keep secrets out of `appsettings.json` — env vars (`DataProvider__ConnectionString`, `Smtp__Password`, …)
   or user-secrets override any config value.
3. Set `AllowedHosts` to your domain and enable `Security:ForceHttps` once TLS is set up.
4. Self-host the Vditor editor assets (the admin editor currently loads from `cdn.jsdelivr.net`)
   and drop the CDN origins from the CSP once vendored.

## Database configuration

`Cms.Studio.Web/appsettings.json`:

```jsonc
"DataProvider": {
  "ProviderName": "MySql",                         // SqlServer | MySql | PostgreSQL | Sqlite
  "ConnectionString": "Server=localhost;Port=3306;Database=cmsstudio;User Id=root;Password=your_password;CharSet=utf8mb4",
  "CharacterSet": "utf8mb4",                       // used when the database is auto-created
  "Collation": "utf8mb4_unicode_ci"
}
```

**MySQL is the production default.** Startup runs a nopCommerce-style bootstrap
(`DatabaseBootstrapper` / `DbInitializer`):

1. **Creates the database** named in the connection string when it does not exist yet —
   `CREATE DATABASE IF NOT EXISTS ... CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci`
   (charset / collation from `CharacterSet` / `Collation`) — and waits until the fresh
   database accepts connections before anything else runs.
2. **Writes the table structure** with `EnsureCreated()`, then non-destructively reconciles
   whatever an older build may be missing (extra tables / columns are added, nothing is
   dropped or rewritten).
3. **Seeds** default settings and sample content on the very first run.

The configured account needs the `CREATE` privilege once; afterwards the app runs with
normal DML rights. A pre-created database works too — just point the connection string at
it. SQLite stays available for zero-config local development
(`"ProviderName": "Sqlite"` / `"ConnectionString": "Data Source=cmsstudio.db"`), and
SQL Server / PostgreSQL get the same auto-create treatment via their "master" / "postgres"
maintenance connections.

## URL map

| URL | Description |
|---|---|
| `/` | Home feed |
| `/blog/{slug}` | Post page (JSON-LD, canonical, OG) |
| `/blog/{slug}.md` | Raw post Markdown (AI friendly) |
| `/category/{slug}` `/tag/{slug}` `/series/{slug}` | Category / tag / series listings |
| `/archive/{year}/{month}` | Monthly archive |
| `/rank/daily` `/rank/weekly` `/rank/monthly` | Daily / Weekly / Monthly rankings |
| `/search?q=` | Search |
| `/rss` `/sitemap.xml` `/robots.txt` | Subscriptions & SEO |
| `/llms.txt` `/llms-full.txt` | LLM site index / full-text mirror |
| `/.well-known/ai-catalog.json` `/.well-known/ard.json` | ARD / AI-Catalog manifest (agentic resources) |
| `/openapi.json` | OpenAPI 3.0 spec of the article API |
| `/admin` | Admin area (posts, **comments moderation**, categories, series, tags, settings) |

## Project structure

```
Cms.Studio.Core   Entities / multi-database DbContext / services (posts, categories, tags, series, stats, settings, Markdown)
Cms.Studio.Web    MVC controllers + Razor views (public + admin, all in English)
```

## Verified

- `dotnet build` passes warning-free (`.NET 10`)
- Smoke tests: all public endpoints, all admin endpoints, the sign-in flow, and the full comment flow
  (send code → verify → pending → approve) pass
- **Machine discovery documents**: `/llms.txt` serves a spec-conformant file (H1 + blockquote + link sections) in
  milliseconds when warm; `/.well-known/ai-catalog.json` validates against the ARD / AI-Catalog catalog schema
  (specVersion + host + entries; every entry carries identifier / displayName / type / url / description +
  representativeQueries). With the database unreachable the endpoints still answer 200 quickly with a minimal
  valid document instead of hanging or returning 5xx.
- **MySQL 8.0 end-to-end**: pointing `appsettings.json` at a running MySQL server where `cmsstudio`
  does **not** exist yet → the database is auto-created with `utf8mb4` / `utf8mb4_unicode_ci`, all 12
  tables and the sample seed are written on first run, and the site answers 200 immediately.
  Also verified: an empty pre-created database receives the full schema, a dropped table / column is
  healed on the next start without re-seeding, and both `mysql_native_password` and
  `caching_sha2_password` accounts work (as does SQLite).

> Schema note: the schema is created with `EnsureCreated` + startup reconciliation, so newer tables /
> columns are added automatically. For SQLite, deleting `Cms.Studio.Web/cmsstudio.db` still resets the
> demo database to fresh sample data.

## Environment note

In environments with a low `RLIMIT_FSIZE` (e.g. some sandboxes), the .NET runtime's W^X feature trips
SIGXFSZ on its 2 TiB JIT memory file. Set `DOTNET_EnableWriteXorExecute=0` to run normally there.

## Editions

This repository ships the **.NET 10 edition** (`net10.0`, EF Core 10, admin UI in English) only.
Older experimental editions are not part of this repo.

## Deployment behind nginx (real visitor IPs)

Reverse proxies hide the client IP: Kestrel only sees the proxy (e.g. `127.0.0.1`). The app
ships with ForwardedHeaders configured to trust **IPv4/IPv6 loopback + private networks**,
so a local nginx just needs to pass the standard headers:

```nginx
location / {
    proxy_pass http://127.0.0.1:1001;
    proxy_set_header Host $host;
    proxy_set_header X-Real-IP $remote_addr;
    proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
    proxy_set_header X-Forwarded-Proto $scheme;
}
```

With these headers, `Connection.RemoteIpAddress` (visitor stats, comment IPs, …) carries the
real client address. If your proxy lives outside those ranges, add its address to
`ForwardedHeadersOptions.KnownProxies` in `Program.cs`. Directly-exposed instances ignore
forged `X-Forwarded-For` headers (untrusted sources are never accepted).
