import http.client
import queue
import socketserver
import threading
import unittest

import websocket
from websockify.websocketproxy import LibProxyServer

from remember_proxy import COOKIE_NAME, RememberProxyHandler


class TargetHandler(socketserver.BaseRequestHandler):
    def handle(self):
        pending = b""
        while True:
            data = self.request.recv(4096)
            if not data:
                return
            pending += data
            while b"\n" in pending:
                line, pending = pending.split(b"\n", 1)
                self.server.lines.put(line)


class ThreadedTarget(socketserver.ThreadingTCPServer):
    allow_reuse_address = True
    daemon_threads = True


class ThreadedProxy(LibProxyServer):
    daemon_threads = True


class BridgeIntegrationTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.target = ThreadedTarget(("127.0.0.1", 0), TargetHandler)
        cls.target.lines = queue.Queue()
        cls.proxy = ThreadedProxy(
            RequestHandlerClass=RememberProxyHandler, listen_host="127.0.0.1", listen_port=0,
            target_host="127.0.0.1", target_port=cls.target.server_address[1])
        # LibProxyServer does not set this attribute, unlike the production server.
        cls.proxy.unix_listen = None
        for server in (cls.target, cls.proxy):
            threading.Thread(target=server.serve_forever, daemon=True).start()
        cls.port = cls.proxy.server_address[1]
        cls.host = f"127.0.0.1:{cls.port}"

    @classmethod
    def tearDownClass(cls):
        for server in (cls.proxy, cls.target):
            server.shutdown()
            server.server_close()

    def request(self, method, origin, body=None):
        connection = http.client.HTTPConnection("127.0.0.1", self.port, timeout=3)
        headers = {"Origin": origin, "X-Forwarded-Proto": "http"}
        if body is not None:
            headers["Content-Type"] = "text/plain"
        connection.request(method, "/session", body=body, headers=headers)
        response = connection.getresponse()
        result = (response.status, response.getheader("Set-Cookie"))
        response.read()
        connection.close()
        return result

    def test_cookie_endpoint_sets_and_clears_secure_cookie(self):
        status, cookie = self.request("POST", f"http://{self.host}", "a" * 64)
        self.assertEqual(status, 204)
        self.assertIn("HttpOnly", cookie)
        self.assertIn("Secure", cookie)
        self.assertIn("SameSite=Strict", cookie)
        status, cookie = self.request("DELETE", f"http://{self.host}")
        self.assertEqual(status, 204)
        self.assertIn("Max-Age=0", cookie)
        self.assertEqual(self.request("POST", "http://evil.example", "a" * 64)[0], 403)
        self.assertEqual(self.request("POST", f"http://{self.host}", "bad")[0], 400)
        self.assertEqual(self.request("DELETE", f"http://{self.host}", "unexpected")[0], 400)

    def test_websocket_substitutes_cookie_without_sending_it_to_javascript(self):
        token = "b" * 64
        ws = websocket.create_connection(
            f"ws://{self.host}/ws", origin=f"http://{self.host}",
            cookie=f"{COOKIE_NAME}={token}", header=["X-Forwarded-Proto: http"],
            subprotocols=["binary"], timeout=3)
        try:
            ws.send_binary(b"public key:test\n")
            ws.send_binary(b"###remembered-login###\n")
            self.assertEqual(self.target.lines.get(timeout=3), b"public key:test")
            self.assertEqual(self.target.lines.get(timeout=3),
                             b"###remembered-login###" + token.encode("ascii"))
        finally:
            ws.close()

    def test_websocket_rejects_cross_origin_requests(self):
        with self.assertRaises(websocket.WebSocketBadStatusException):
            websocket.create_connection(
                f"ws://{self.host}/ws", origin="http://evil.example",
                header=["X-Forwarded-Proto: http"], timeout=3)


if __name__ == "__main__":
    unittest.main()
