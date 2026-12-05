"""Synthetic loopback issuer and session API for the Rust CLI integration test."""

import json
import ssl
import sys
from http.server import BaseHTTPRequestHandler, HTTPServer
from pathlib import Path
from urllib.parse import parse_qs


SESSION = "00000000-0000-4000-8000-000000000001"
DEVICE_GRANT = "urn:ietf:params:oauth:grant-type:device_code"


class Handler(BaseHTTPRequestHandler):
    def reply(self, status, payload):
        body = json.dumps(payload).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, *_):
        pass

    def do_GET(self):
        origin = self.server.origin
        if self.path == "/.well-known/openid-configuration":
            return self.reply(200, {
                "issuer": origin + "/",
                "device_authorization_endpoint": origin + "/device",
                "token_endpoint": origin + "/token",
            })
        if self.path != f"/v1/sessions/{SESSION}" or self.headers.get("X-Session-Token") != "synthetic-session-capability":
            return self.reply(404, {})
        bearer = self.headers.get("Authorization")
        if bearer not in ("Bearer access-two", "Bearer access-three"):
            return self.reply(401, {})
        self.reply(200, {"data": {"sessionId": SESSION, "status": "active", "virtualIp": "10.80.1.4"}})

    def do_POST(self):
        form = parse_qs(self.rfile.read(int(self.headers["Content-Length"])).decode())
        if form.get("client_id") != ["cli-test"]:
            return self.reply(400, {"error": "invalid_client"})
        if self.path == "/device" and form.get("scope") == ["vpn.sessions offline_access"]:
            return self.reply(200, {
                "device_code": "synthetic-device-code",
                "user_code": "TEST-CODE",
                "verification_uri": self.server.origin + "/verify",
                "expires_in": 30,
                "interval": 1,
            })
        if self.path != "/token":
            return self.reply(404, {})
        if form.get("grant_type") == [DEVICE_GRANT]:
            if form.get("device_code") == ["denied"]:
                return self.reply(400, {"error": "access_denied"})
            if form.get("device_code") == ["slow"]:
                return self.reply(400, {"error": "slow_down"})
            if form.get("device_code") == ["synthetic-device-code"]:
                self.server.device_polls += 1
                if self.server.device_polls == 1:
                    return self.reply(400, {"error": "authorization_pending"})
                return self.reply(200, {"token_type": "Bearer", "access_token": "access-one",
                                        "refresh_token": "refresh-one", "expires_in": 120})
        if form.get("grant_type") == ["refresh_token"]:
            refresh_token = form.get("refresh_token")
            if refresh_token == ["refresh-one"] and not self.server.first_rotated:
                self.server.first_rotated = True
                return self.reply(200, {"token_type": "Bearer", "access_token": "access-two",
                                        "refresh_token": "refresh-two", "expires_in": 120})
            if refresh_token == ["refresh-two"]:
                if not self.server.refresh_failed:
                    self.server.refresh_failed = True
                    return self.reply(503, {})
                return self.reply(200, {"token_type": "bearer", "access_token": "access-three", "expires_in": 90})
        self.reply(400, {"error": "invalid_grant"})


def run(directory):
    with HTTPServer(("127.0.0.1", 0), Handler) as server:
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        context.load_cert_chain(directory / "pki/server/server.crt", directory / "pki/server/server.key")
        server.socket = context.wrap_socket(server.socket, server_side=True)
        server.origin = f"https://127.0.0.1:{server.server_port}"
        server.device_polls = 0
        server.first_rotated = False
        server.refresh_failed = False
        (directory / "origin").write_text(server.origin)
        server.serve_forever()


if __name__ == "__main__":
    run(Path(sys.argv[1]))
