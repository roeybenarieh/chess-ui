import unittest

from remember_proxy import cookie_token, is_same_origin, rewrite_messages, session_cookie


class RememberProxyTests(unittest.TestCase):
    def test_only_accepts_same_origin_over_https(self):
        headers = {"Host": "chess.example", "Origin": "https://chess.example",
                   "X-Forwarded-Proto": "https"}
        self.assertTrue(is_same_origin(headers))
        self.assertFalse(is_same_origin({**headers, "Origin": "https://evil.example"}))
        self.assertFalse(is_same_origin({**headers, "Origin": "http://chess.example"}))
        self.assertFalse(is_same_origin({**headers, "X-Forwarded-Proto": "http"}))
        self.assertFalse(is_same_origin({"Host": "chess.example"}))

    def test_localhost_http_is_permitted_for_development(self):
        self.assertTrue(is_same_origin({"Host": "localhost:8080",
                                       "Origin": "http://localhost:8080",
                                       "X-Forwarded-Proto": "http"}))
        self.assertFalse(is_same_origin({"Host": "localhost.evil:8080",
                                        "Origin": "http://localhost.evil:8080",
                                        "X-Forwarded-Proto": "http"}))

    def test_cookie_has_secure_bounded_attributes(self):
        header = session_cookie("a" * 64)
        self.assertIn("__Host-chess-remember=" + "a" * 64, header)
        for attribute in ("HttpOnly", "Secure", "SameSite=Strict", "Path=/", "Max-Age=2592000"):
            self.assertIn(attribute, header)
        self.assertIn("Max-Age=0", session_cookie(None))

    def test_cookie_parser_rejects_invalid_and_duplicate_values(self):
        token = "a" * 64
        self.assertEqual(cookie_token("__Host-chess-remember=" + token), token)
        self.assertIsNone(cookie_token("__Host-chess-remember=bad"))
        self.assertIsNone(cookie_token("__Host-chess-remember=" + token +
                                       "; __Host-chess-remember=" + token))

    def test_bridge_injects_cookie_only_for_the_exact_resume_message(self):
        token = "1" * 64
        frames = [b"public key:test\n", b"###remembered-login###\n",
                  b"###remembered-login###untrusted\n"]
        self.assertEqual(rewrite_messages(frames, token),
                         [frames[0], b"###remembered-login###" + token.encode() + b"\n", frames[2]])
        self.assertEqual(rewrite_messages([frames[1]], None), [frames[1]])


if __name__ == "__main__":
    unittest.main()
