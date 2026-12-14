"""Local preview of the Whales site with the same security headers as nginx/whales-site.conf.

    python website/tools/serve.py            # http://127.0.0.1:8088
    python website/tools/serve.py --port 9000

The site uses ES modules, so it has to be served over HTTP (opening index.html as a file won't run the scripts).
"""
from __future__ import annotations

import argparse
import functools
import http.server
import re
import secrets
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
SITE = ROOT / "site"
HEADERS_CONF = ROOT / "nginx" / "whales-site.conf"
# nginx variables the add_header lines may use. $request_id is 16 random bytes in hex, new for every request.
NGINX_VARIABLES = {"$request_id"}


def load_headers() -> list[tuple[str, str]]:
    """Read the add_header lines from the nginx server block, so local and production headers stay identical."""
    headers = []
    pattern = re.compile(r'^\s*add_header\s+([\w-]+)\s+"(.*)"\s+always;\s*$')
    for line in HEADERS_CONF.read_text(encoding="utf-8").splitlines():
        m = pattern.match(line)
        if m:
            unknown = set(re.findall(r"\$\w+", m.group(2))) - NGINX_VARIABLES
            if unknown:
                raise SystemExit(f"{HEADERS_CONF}: add_header {m.group(1)} uses {', '.join(sorted(unknown))}, which serve.py can't fill in")
            headers.append((m.group(1), m.group(2)))
    if not headers:
        raise SystemExit(f"No add_header lines found in {HEADERS_CONF}")
    return headers


class Handler(http.server.SimpleHTTPRequestHandler):
    extra_headers: list[tuple[str, str]] = []
    extensions_map = {
        **http.server.SimpleHTTPRequestHandler.extensions_map,
        ".js": "application/javascript",
        ".svg": "image/svg+xml",
        ".woff2": "font/woff2",
    }

    def end_headers(self) -> None:
        request_id = secrets.token_hex(16)
        for name, value in self.extra_headers:
            self.send_header(name, value.replace("$request_id", request_id))
        self.send_header("Cache-Control", "no-cache")
        super().end_headers()

    def send_error(self, code, message=None, explain=None):
        page = SITE / "404.html"
        if code == 404 and page.is_file():
            body = page.read_bytes()
            self.send_response(404)
            self.send_header("Content-Type", "text/html; charset=utf-8")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            if self.command != "HEAD":
                self.wfile.write(body)
            return
        super().send_error(code, message, explain)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--port", type=int, default=8088)
    parser.add_argument("--bind", default="127.0.0.1")
    args = parser.parse_args()

    Handler.extra_headers = load_headers()
    handler = functools.partial(Handler, directory=str(SITE))
    with http.server.ThreadingHTTPServer((args.bind, args.port), handler) as server:
        print(f"Serving {SITE} on http://{args.bind}:{args.port}  (Ctrl+C to stop)")
        try:
            server.serve_forever()
        except KeyboardInterrupt:
            pass


if __name__ == "__main__":
    main()
