# Whales website

A static showcase site for Whales: plain HTML, CSS and JavaScript (ES modules), no build step and no external
requests except the public GitHub API for the latest release. It is served as one more server block in the
linuxserver.io nginx container, next to the other sites, and published through cloudflared.

```
website/
├── nginx/whales-site.conf      server block to paste into the container's default.conf
├── site/                       the website itself (copy its contents to /config/www/whales)
│   ├── index.html              home page
│   ├── docs.html               every option explained
│   ├── 404.html
│   ├── favicon.svg, robots.txt
│   └── assets/
│       ├── css/site.css
│       ├── js/config.js        repo name, Discord link, cache time
│       ├── js/site.js          menu, tabs, lightbox, live GitHub release data
│       ├── js/paths.js         movement paths, ported from Aimmy2/InputLogic/PathShapes.cs
│       ├── js/lab.js           movement path lab (Aim page preview)
│       ├── js/hero.js          hero "Live view" illustration
│       ├── fonts/              Atkinson Hyperlegible (from the app, SIL OFL, licence in the font files)
│       └── img/                app screenshots, logo, icon sprite
└── tools/serve.py              local preview with the production headers
```

## Preview on Windows

ES modules don't run from `file://`, so use the included server:

```powershell
python website\tools\serve.py
```

Then open http://127.0.0.1:8088. It reads the `add_header` lines from `nginx/whales-site.conf` and sends the
same headers, so a Content Security Policy problem shows up locally too.

## Deploy on CasaOS (linuxserver.io nginx container)

1. **Copy the site.** Copy the *contents* of `website/site/` into a new folder `www/whales` inside the host
   folder that is mapped to the container's `/config` (CasaOS: the nginx app → Settings → Volumes shows which
   host folder that is). Inside the container it must end up as `/config/www/whales/index.html`.

   From Windows over SSH, for example (replace the user, address and host path with yours):

   ```powershell
   scp -r website\site\* casaos@192.168.1.50:/DATA/AppData/nginx/config/www/whales/
   ```

   The CasaOS Files app can upload the folder too.

2. **Add the server block.** Paste the whole `server { ... }` block from `nginx/whales-site.conf` at the end of
   `/config/nginx/site-confs/default.conf`, after your other sites. It listens on **9113**; pick another port if
   that one is taken, and change both `listen` lines.

3. **Publish the port.** In CasaOS: nginx app → Settings → Ports → add host `9113` → container `9113`, TCP.
   Saving restarts the container, which also loads the new server block.

4. **Check it:** open `http://<casaos-ip>:9113`. If nginx doesn't come back after the restart, there is a typo in
   `default.conf`; the container log in CasaOS shows the line. To test the config without a restart:
   `docker exec <nginx-container> nginx -t`, then `docker exec <nginx-container> nginx -s reload`.

**Updating the site later:** copy the new files over the old ones in `/config/www/whales`. No restart is
needed. Pages, CSS and JS are sent with `Cache-Control: no-cache`, so browsers and Cloudflare revalidate and pick
up changes at once. Fonts and images are cached for 30 days, so give a changed image a new file name.

## Put it on your domain with cloudflared

Cloudflare Zero Trust dashboard → **Networks → Tunnels →** your tunnel **→ Public Hostname → Add**:

| Field | Value |
|---|---|
| Subdomain / Domain | for example `whales` / `yourdomain.com` |
| Service type | `HTTP` |
| URL | `<casaos-lan-ip>:9113` (the same way your other sites are routed) |

Turn on **Always Use HTTPS** for the zone in Cloudflare; the server block only speaks HTTP on the LAN.

Once the hostname is known, set up link previews (Discord, X, etc. need absolute URLs): in `site/index.html`,
replace the commented `og:url` / `og:image` lines near the top with your real hostname and change
`twitter:card` to `summary_large_image`.

## If you get a 404

Which 404 it is tells you where the problem is. The Whales server block sends a `Content-Security-Policy`
header on every answer, its 404s included, and its 404 page says "Missed the target".

| What you see | Where it comes from | Fix |
|---|---|---|
| The Whales "Missed the target" page on `/` | The Whales block answered but `index.html` isn't at `/config/www/whales/index.html` | Copy the *contents* of `website/site/`, not the folder itself (a common slip is `/config/www/whales/site/index.html`). |
| nginx's plain "404 Not Found" page | Another server block answered: the tunnel or the port mapping points at another port (for example 80, whose default block falls through to `index.php`) | Route the hostname to `<casaos-ip>:9113`, and publish host 9113 to container 9113. |
| A blank browser "HTTP ERROR 404" | cloudflared itself: no ingress rule matched the hostname, so its final `http_status:404` rule answered | Add the public hostname to this tunnel (or, with a `config.yml`, add an ingress rule above the 404 rule and restart cloudflared). |
| 502 Bad Gateway | Nothing is listening on the tunnel's target | The server block isn't loaded (restart the nginx container) or port 9113 isn't published. |

`tools/check-site.sh` checks all of this on the CasaOS machine. Copy it over and run it with your hostname:

```powershell
scp website\tools\check-site.sh casaos@192.168.1.50:~/
```

```bash
bash ~/check-site.sh whales.yourdomain.com
```

## Settings

`site/assets/js/config.js`:

| Setting | What it does |
|---|---|
| `repo` | GitHub `owner/name` the page asks for releases. If you rename the repository, also search-replace it in `index.html` and `docs.html`, which link to it directly so links work without JavaScript. |
| `discordUrl` | Empty: no Discord buttons. Put an invite link here to show them in the header and footer. |
| `cacheMinutes` | How long a visitor's browser reuses the GitHub answer (the API allows 60 unauthenticated requests per hour per visitor IP). |
| `fullAssetPattern`, `appOnlyAssetPattern` | Which release files are the full and the app-only download. |

## What updates by itself

With JavaScript on and GitHub reachable, the page fills in from the GitHub Releases API: the version on the
buttons, the download links, file sizes and download counts, and the changelog. Without it (offline, rate
limited, a private repository) the page keeps the text built into the HTML, which matches v2.6.1. Download
counts are only shown when they come from GitHub.

## The interactive parts

- **Movement path lab** (`paths.js`, `lab.js`): a line-by-line port of `PathShapes`, `AimPathController` and the
  Aim page preview simulation (`MainWindow.MovementPreview.cs`). The only difference: C#'s `System.Random` is
  replaced by a seeded generator, so the Human path's random curve and the jitter differ from the app's exact
  values. If the C# path code changes, port the change to `paths.js`.
- **Hero Live view** (`hero.js`): an illustration. The figures, boxes and confidence numbers are made up; the
  crosshair is moved by the ported `AimPathController`. The page labels it as an illustration.
- Both respect "reduce motion" and stop animating when scrolled out of view.

## Config share codes (`config-share/`)

Whales' **Create config share code** uploads a config here and gets a short code (`ABCD-EFGH`); **Use a config
code** gets it back. It's a Cloudflare Worker with a D1 database on the free plan, routed at
`whales.raggy.cc/api/configs*` in front of the site (the rest of the site still comes through the tunnel).
Limits: 10 codes an hour and 30 a day per uploader (an IPv6 /64 counts as one), 2,000 codes and 4 MB a day in
all, and new codes stop at 400 MB stored (codes made before keep working). Uploaders' IPs are only kept as a
keyed hash. Codes don't expire, and there's no delete yet: remove one by hand with
`npx wrangler d1 execute whales-config-share --remote --command "DELETE FROM configs WHERE code = 'ABCDEFGH'"`.

First setup, from `website\config-share` (Node.js 18 or newer):

```powershell
npm install
npx wrangler login
npx wrangler d1 create whales-config-share
```

Put the `database_id` it prints into `wrangler.toml`, then:

```powershell
npx wrangler d1 execute whales-config-share --remote --file=schema.sql
npx wrangler secret put IP_SALT
npx wrangler deploy
```

For `IP_SALT`, paste a long random string (for example `python -c "import secrets; print(secrets.token_hex(32))"`).
Recommended in the Cloudflare dashboard: a rate limiting rule (Security → WAF) for `whales.raggy.cc/api/configs*`,
so a flood of requests is stopped before it counts against the free plan's 100,000 Worker requests a day.

Test locally with `npx wrangler d1 execute whales-config-share --local --file=schema.sql`, `npx wrangler dev`, and
start a Whales test copy with `WHALES_CONFIG_SHARE_URL=http://127.0.0.1:8787/api/configs` in its environment.
