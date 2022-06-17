"""Same-origin cookie endpoint and WebSocket-to-TCP bridge for the web client."""

import os
import re
from urllib.parse import urlsplit

from websockify.websocketproxy import ProxyRequestHandler, WebSocketProxy


COOKIE_NAME = "__Host-chess-remember"
COOKIE_SECONDS = 30 * 24 * 60 * 60
TOKEN = re.compile(r"[0-9a-f]{64}\Z")
RESUME_REQUEST = b"###remembered-login###\n"


def is_same_origin(headers):
    """Trust the forwarded scheme only when this bridge is behind a trusted proxy."""
    host = headers.get("Host", "")
    origin = headers.get("Origin", "")
    scheme = headers.get("X-Forwarded-Proto", "")
    try:
        parsed = urlsplit(origin)
        if (not host or parsed.netloc.lower() != host.lower() or parsed.username
                or parsed.password or parsed.path or parsed.query or parsed.fragment
                or parsed.scheme != scheme):
            return False
        if scheme == "https":
            return True
        return scheme == "http" and parsed.hostname in ("localhost", "127.0.0.1", "::1")
    except ValueError:
        return False


def session_cookie(token):
    if token is not None and not TOKEN.fullmatch(token):
        raise ValueError("invalid token")
    value = token or ""
    age = COOKIE_SECONDS if token is not None else 0
    return (f"{COOKIE_NAME}={value}; Max-Age={age}; Path=/; "
            "HttpOnly; Secure; SameSite=Strict")


def cookie_token(header):
    values = []
    for part in (header or "").split(";"):
        name, separator, value = part.strip().partition("=")
        if separator and name == COOKIE_NAME:
            values.append(value)
    if len(values) == 1 and TOKEN.fullmatch(values[0]):
        return values[0]
    return None


def rewrite_messages(frames, token):
    if not token:
        return frames
    replacement = b"###remembered-login###" + token.encode("ascii") + b"\n"
    return [replacement if frame == RESUME_REQUEST else frame for frame in frames]


class RememberProxyHandler(ProxyRequestHandler):
    def handle_upgrade(self):
        if self.path != "/ws" or not is_same_origin(self.headers):
            self.send_error(403)
            return
        super().handle_upgrade()

    def recv_frames(self):
        frames, closed = super().recv_frames()
        return rewrite_messages(frames, cookie_token(self.headers.get("Cookie"))), closed

    def cookie_response(self, value):
        self.send_response(204)
        self.send_header("Set-Cookie", session_cookie(value))
        self.send_header("Cache-Control", "no-store")
        self.send_header("Content-Length", "0")
        self.end_headers()

    def valid_cookie_request(self):
        if self.path != "/session" or not is_same_origin(self.headers):
            self.close_connection = True
            self.send_error(403)
            return False
        return True

    def do_POST(self):
        if not self.valid_cookie_request():
            return
        if (self.headers.get("Content-Length") != "64"
                or self.headers.get("Transfer-Encoding")
                or self.headers.get_content_type() != "text/plain"):
            self.close_connection = True
            self.send_error(400)
            return
        try:
            value = self.rfile.read(64).decode("ascii")
        except UnicodeDecodeError:
            value = ""
        if not TOKEN.fullmatch(value):
            self.send_error(400)
            return
        self.cookie_response(value)

    def do_DELETE(self):
        if not self.valid_cookie_request():
            return
        if self.headers.get("Transfer-Encoding") or self.headers.get("Content-Length", "0") != "0":
            self.close_connection = True
            self.send_error(400)
            return
        self.cookie_response(None)


if __name__ == "__main__":
    server = WebSocketProxy(
        RequestHandlerClass=RememberProxyHandler,
        listen_host="0.0.0.0",
        listen_port=6080,
        target_host=os.environ.get("CHESS_SERVER_HOST", "server"),
        target_port=int(os.environ.get("CHESS_SERVER_PORT", "500")),
    )
    server.start_server()
