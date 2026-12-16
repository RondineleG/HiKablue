"""Loopback OIDC issuer with disposable signing keys for the WireGuard lab."""

import base64
import json
import ssl
import subprocess
import sys
import time
from http.server import BaseHTTPRequestHandler, HTTPServer
from pathlib import Path
from urllib.parse import parse_qs

DEVICE_GRANT = "urn:ietf:params:oauth:grant-type:device_code"


def encoded(data):
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode()


def signed_access_token(issuer, key, now, ttl, subject="device-user", scope="vpn.sessions"):
    header = {"alg": "RS256", "kid": "lab", "typ": "JWT"}
    claims = {
        "iss": issuer,
        "aud": "hikablue-api",
        "sub": subject,
        "scope": scope,
        "iat": now,
        "nbf": now,
        "exp": now + ttl,
    }
    message = ".".join(encoded(json.dumps(part).encode()) for part in (header, claims))
    signature = subprocess.check_output(
        ["openssl", "dgst", "-sha256", "-sign", str(key)], input=message.encode()
    )
    return f"{message}.{encoded(signature)}"


class Handler(BaseHTTPRequestHandler):
    def reply(self, status, payload):
        body = json.dumps(payload).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        issuer = self.server.issuer
        if self.path == "/.well-known/openid-configuration":
            return self.reply(200, {
                "issuer": issuer,
                "jwks_uri": issuer + "keys",
                "token_endpoint": issuer + "token",
                "device_authorization_endpoint": issuer + "device",
            })
        if self.path == "/keys":
            return self.reply(200, {"keys": [self.server.public_key]})
        self.reply(404, {})

    def do_POST(self):
        form = parse_qs(self.rfile.read(int(self.headers["Content-Length"])).decode())
        if form.get("client_id") != ["hikablue-lab"]:
            return self.reply(400, {"error": "invalid_client"})
        issuer = self.server.issuer
        if self.path == "/device" and form.get("scope") == ["vpn.sessions offline_access"]:
            return self.reply(200, {
                "device_code": "laboratory-device",
                "user_code": "LAB-ONLY",
                "verification_uri": issuer + "verify",
                "expires_in": 30,
                "interval": 1,
            })
        if self.path != "/token":
            return self.reply(404, {})

        grant_type = form.get("grant_type")
        now = int(time.time())
        if grant_type == [DEVICE_GRANT] and form.get("device_code") == ["laboratory-device"]:
            ttl, refresh = 20, "lab-refresh-one"
            (self.server.directory / "original-expiry").write_text(str(now + ttl))
        elif grant_type == ["refresh_token"] and form.get("refresh_token") == ["lab-refresh-one"]:
            ttl, refresh = 120, "lab-refresh-two"
        else:
            return self.reply(400, {"error": "invalid_grant"})
        self.reply(200, {
            "access_token": signed_access_token(issuer, self.server.signing_key, now, ttl),
            "token_type": "Bearer",
            "expires_in": ttl,
            "refresh_token": refresh,
        })


def run(directory):
    key = directory / "signing-pair.pem"
    subprocess.run(
        ["openssl", "genpkey", "-algorithm", "RSA", "-out", str(key), "-pkeyopt", "rsa_keygen_bits:2048"],
        check=True,
        stderr=subprocess.DEVNULL,
    )
    output = subprocess.check_output(["openssl", "rsa", "-in", str(key), "-noout", "-modulus"], text=True)
    modulus = bytes.fromhex(output.strip().split("=", 1)[1])
    with HTTPServer(("127.0.0.1", 0), Handler) as server:
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        context.load_cert_chain(directory / "pki/server/server.crt", directory / "pki/server/server.key")
        server.socket = context.wrap_socket(server.socket, server_side=True)
        server.issuer = f"https://127.0.0.1:{server.server_port}/"
        server.signing_key = key
        server.public_key = {
            "kid": "lab", "kty": "RSA", "use": "sig", "alg": "RS256",
            "n": encoded(modulus), "e": encoded(b"\x01\x00\x01"),
        }
        server.directory = directory
        automation_token = directory / "automation-token"
        automation_token.touch(mode=0o600, exist_ok=False)
        automation_token.write_text(signed_access_token(server.issuer, key, int(time.time()), 300,
                                                       "norand-lab-service", "vpn.sessions.automation"))
        (directory / "issuer").write_text(server.issuer)
        server.serve_forever()


if __name__ == "__main__":
    run(Path(sys.argv[1]))
