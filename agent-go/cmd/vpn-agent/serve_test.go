package main

import (
	"bytes"
	"context"
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/x509"
	"crypto/x509/pkix"
	"encoding/binary"
	"encoding/json"
	"encoding/pem"
	"io"
	"math/big"
	"net"
	"os"
	"path/filepath"
	"sync/atomic"
	"testing"
	"time"
)

func writeTestPKI(t *testing.T, dir string) (ca, cert, key string) {
	t.Helper()
	caKey, err := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	caTmpl := &x509.Certificate{
		SerialNumber: big.NewInt(1), Subject: pkix.Name{CommonName: "test ca"},
		NotBefore: time.Now().Add(-time.Hour), NotAfter: time.Now().Add(time.Hour),
		IsCA: true, KeyUsage: x509.KeyUsageCertSign, BasicConstraintsValid: true,
	}
	caDER, err := x509.CreateCertificate(rand.Reader, caTmpl, caTmpl, &caKey.PublicKey, caKey)
	if err != nil {
		t.Fatal(err)
	}
	caCert, err := x509.ParseCertificate(caDER)
	if err != nil {
		t.Fatal(err)
	}
	nodeKey, err := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	nodeTmpl := &x509.Certificate{
		SerialNumber: big.NewInt(2), Subject: pkix.Name{CommonName: "exit-node"},
		NotBefore: time.Now().Add(-time.Hour), NotAfter: time.Now().Add(time.Hour),
		KeyUsage: x509.KeyUsageDigitalSignature, ExtKeyUsage: []x509.ExtKeyUsage{x509.ExtKeyUsageClientAuth},
	}
	nodeDER, err := x509.CreateCertificate(rand.Reader, nodeTmpl, caCert, &nodeKey.PublicKey, caKey)
	if err != nil {
		t.Fatal(err)
	}
	keyDER, err := x509.MarshalECPrivateKey(nodeKey)
	if err != nil {
		t.Fatal(err)
	}
	write := func(name string, block *pem.Block, mode os.FileMode) string {
		path := filepath.Join(dir, name)
		if err := os.WriteFile(path, pem.EncodeToMemory(block), mode); err != nil {
			t.Fatal(err)
		}
		return path
	}
	ca = write("ca.crt", &pem.Block{Type: "CERTIFICATE", Bytes: caDER}, 0o644)
	cert = write("node.crt", &pem.Block{Type: "CERTIFICATE", Bytes: nodeDER}, 0o644)
	key = write("node.key", &pem.Block{Type: "EC PRIVATE KEY", Bytes: keyDER}, 0o600)
	return ca, cert, key
}

func sessionsSocket(t *testing.T) string {
	t.Helper()
	backend := &atomic.Value{}
	backend.Store("backend-test")
	return sessionsSocketWithBackend(t, backend)
}

func sessionsSocketWithBackend(t *testing.T, backend *atomic.Value) string {
	t.Helper()
	path := filepath.Join(t.TempDir(), "control.sock")
	l, err := net.Listen("unix", path)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { l.Close() })
	go func() {
		for {
			c, err := l.Accept()
			if err != nil {
				return
			}
			go func(c net.Conn) {
				defer c.Close()
				var n uint32
				if binary.Read(c, binary.BigEndian, &n) != nil {
					return
				}
				buf := make([]byte, n)
				if _, err := io.ReadFull(c, buf); err != nil {
					return
				}
				var req struct {
					RequestID string `json:"request_id"`
				}
				_ = json.Unmarshal(buf, &req)
				resp, _ := json.Marshal(map[string]any{
					"request_id": req.RequestID, "version": 1, "status": "ok",
					"result": map[string]any{"backend_instance_id": backend.Load().(string), "peers": []any{}},
				})
				_ = binary.Write(c, binary.BigEndian, uint32(len(resp)))
				_, _ = c.Write(resp)
			}(c)
		}
	}()
	return path
}

func TestServeRequiresMTLSArguments(t *testing.T) {
	var out, errout bytes.Buffer
	if code := run([]string{"-serve"}, &out, &errout); code != 2 {
		t.Fatalf("exit %d", code)
	}
}

func TestServeStartsChannelAndStopsWithContext(t *testing.T) {
	dir := t.TempDir()
	ca, cert, key := writeTestPKI(t, dir)
	ctx, cancel := context.WithCancel(context.Background())
	done := make(chan int, 1)
	go func() {
		var out, errout bytes.Buffer
		done <- runWithContext(ctx, []string{
			"-serve", "-orchestrator", "127.0.0.1:1",
			"-ca", ca, "-cert", cert, "-key", key, "-node-id", "exit-node",
			"-control-sock", sessionsSocket(t),
			"-metrics-sock", filepath.Join(dir, "metrics.sock"),
			"-state-dir", filepath.Join(dir, "agent-state"),
		}, &out, &errout)
	}()
	time.Sleep(650 * time.Millisecond)
	cancel()
	select {
	case code := <-done:
		if code != 0 {
			t.Fatalf("exit %d", code)
		}
	case <-time.After(3 * time.Second):
		t.Fatal("serve did not stop with context")
	}
}

func TestServeExitsWhenBackendInstanceChanges(t *testing.T) {
	dir := t.TempDir()
	ca, cert, key := writeTestPKI(t, dir)
	backend := &atomic.Value{}
	backend.Store("backend-test")
	done := make(chan int, 1)
	var out, errout bytes.Buffer
	go func() {
		done <- runWithContext(context.Background(), []string{
			"-serve", "-orchestrator", "127.0.0.1:1",
			"-ca", ca, "-cert", cert, "-key", key, "-node-id", "exit-node",
			"-control-sock", sessionsSocketWithBackend(t, backend),
			"-metrics-sock", filepath.Join(dir, "metrics.sock"),
			"-state-dir", filepath.Join(dir, "agent-state"),
		}, &out, &errout)
	}()
	time.Sleep(300 * time.Millisecond)
	backend.Store("backend-restarted")
	select {
	case code := <-done:
		if code != 0 || !bytes.Contains(errout.Bytes(), []byte("backend instance changed")) {
			t.Fatalf("exit %d stderr %q", code, errout.String())
		}
	case <-time.After(3 * time.Second):
		t.Fatal("serve did not exit after backend instance changed")
	}
}

func TestServeKeepsExpiryStateOutsideReadOnlySocketDir(t *testing.T) {
	dir := t.TempDir()
	ca, cert, key := writeTestPKI(t, dir)
	socketDir := filepath.Join(dir, "engine")
	if err := os.Mkdir(socketDir, 0o755); err != nil {
		t.Fatal(err)
	}
	sock := filepath.Join(socketDir, "control.sock")
	l, err := net.Listen("unix", sock)
	if err != nil {
		t.Fatal(err)
	}
	defer l.Close()
	go func() {
		for {
			c, err := l.Accept()
			if err != nil {
				return
			}
			_ = c.Close()
		}
	}()
	if err := os.Chmod(socketDir, 0o555); err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { _ = os.Chmod(socketDir, 0o755) })

	ctx, cancel := context.WithCancel(context.Background())
	done := make(chan int, 1)
	var out, errout bytes.Buffer
	go func() {
		done <- runWithContext(ctx, []string{
			"-serve", "-orchestrator", "127.0.0.1:1",
			"-ca", ca, "-cert", cert, "-key", key, "-node-id", "exit-node",
			"-control-sock", sock,
			"-metrics-sock", filepath.Join(dir, "metrics.sock"),
			"-state-dir", filepath.Join(dir, "agent-state"),
		}, &out, &errout)
	}()
	time.Sleep(200 * time.Millisecond)
	cancel()
	select {
	case code := <-done:
		if code != 1 || !bytes.Contains(errout.Bytes(), []byte("read engine backend instance")) {
			t.Fatalf("exit %d stderr %q", code, errout.String())
		}
	case <-time.After(3 * time.Second):
		t.Fatal("serve did not stop with context")
	}
}

func TestServeReportsMissingControlSocket(t *testing.T) {
	dir := t.TempDir()
	ca, cert, key := writeTestPKI(t, dir)
	var out, errout bytes.Buffer
	code := runWithContext(context.Background(), []string{
		"-serve", "-orchestrator", "127.0.0.1:1",
		"-ca", ca, "-cert", cert, "-key", key, "-node-id", "exit-node",
		"-control-sock", filepath.Join(dir, "missing.sock"),
		"-state-dir", filepath.Join(dir, "agent-state"),
	}, &out, &errout)
	if code != 1 {
		t.Fatalf("exit %d stderr %q", code, errout.String())
	}
}

func TestServeRejectsSharedExpiryStateDirectory(t *testing.T) {
	dir := t.TempDir()
	ca, cert, key := writeTestPKI(t, dir)
	shared := filepath.Join(dir, "shared")
	if err := os.Mkdir(shared, 0o700); err != nil {
		t.Fatal(err)
	}
	if err := os.Chmod(shared, 0o755); err != nil {
		t.Fatal(err)
	}
	var out, errout bytes.Buffer
	code := runWithContext(context.Background(), []string{
		"-serve", "-orchestrator", "127.0.0.1:1",
		"-ca", ca, "-cert", cert, "-key", key, "-node-id", "exit-node",
		"-control-sock", filepath.Join(dir, "missing.sock"),
		"-state-dir", shared,
	}, &out, &errout)
	if code != 1 || !bytes.Contains(errout.Bytes(), []byte("private")) {
		t.Fatalf("exit %d stderr %q", code, errout.String())
	}
}

func TestReconnectDelayResetsOnlyAfterStableStream(t *testing.T) {
	now := time.Now()
	delay, next := reconnectDelays(8*time.Second, time.Time{}, now)
	if delay != 8*time.Second || next != 10*time.Second {
		t.Fatalf("unstable connection delay = %s next = %s", delay, next)
	}
	delay, next = reconnectDelays(500*time.Millisecond, now.Add(-time.Second), now)
	if delay != 500*time.Millisecond || next != time.Second {
		t.Fatalf("short-lived connection delay = %s next = %s", delay, next)
	}
	delay, next = reconnectDelays(10*time.Second, now.Add(-reconnectStableAfter), now)
	if delay != reconnectInitialDelay || next != reconnectInitialDelay {
		t.Fatalf("stable connection delay = %s next = %s", delay, next)
	}
}

func TestServeRejectsCorruptExpiryState(t *testing.T) {
	dir := t.TempDir()
	if err := os.Chmod(dir, 0o700); err != nil {
		t.Fatal(err)
	}
	ca, cert, key := writeTestPKI(t, dir)
	if err := os.WriteFile(filepath.Join(dir, "expiry.json"), []byte("{"), 0o600); err != nil {
		t.Fatal(err)
	}
	ctx, cancel := context.WithTimeout(context.Background(), 2*time.Second)
	defer cancel()

	var out, errout bytes.Buffer
	code := runWithContext(ctx, []string{
		"-serve", "-orchestrator", "127.0.0.1:1",
		"-ca", ca, "-cert", cert, "-key", key, "-node-id", "exit-node",
		"-control-sock", sessionsSocket(t),
		"-state-dir", dir,
	}, &out, &errout)
	if code != 1 || !bytes.Contains(errout.Bytes(), []byte("load expiry state: decode expiry state")) {
		t.Fatalf("exit %d stderr %q", code, errout.String())
	}
}

func TestWireGuardServeCleansUpWhenStoppedOrOwnershipDisappears(t *testing.T) {
	for _, loseOwnership := range []bool{false, true} {
		t.Run(map[bool]string{false: "shutdown", true: "lost backend"}[loseOwnership], func(t *testing.T) {
			dir := t.TempDir()
			ca, cert, key := writeTestPKI(t, dir)
			link := filepath.Join(dir, "link-state")
			t.Setenv("HIKABLUE_WG_FIXTURE_LINK", link)
			t.Setenv("PATH", dir+":"+os.Getenv("PATH"))
			scripts := map[string]string{
				"ip": `#!/bin/sh
if [ "$1" = netns ]; then shift 3; exec "$@"; fi
case "$*" in
'-json link show')
    if [ -s "$HIKABLUE_WG_FIXTURE_LINK" ]; then
        printf '[{"ifname":"hkwg0","ifalias":"%s"}]\n' "$(cat "$HIKABLUE_WG_FIXTURE_LINK")"
    else
        printf '[]\n'
    fi;;
'link add dev hkwg0 type wireguard') ;;
'link set dev hkwg0 alias '*) printf '%s\n' "$6" > "$HIKABLUE_WG_FIXTURE_LINK";;
'address add 10.80.1.1/24 dev hkwg0'|'link set dev hkwg0 up') ;;
'link delete dev hkwg0') truncate -s 0 "$HIKABLUE_WG_FIXTURE_LINK";;
*) exit 1;;
esac
`,
				"wg": `#!/bin/sh
case "$*" in
'show hkwg0 public-key') printf 'AQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQE=\n';;
'set hkwg0 listen-port 51820 private-key '*) ;;
*) exit 1;;
esac
`,
			}
			for program, script := range scripts {
				if err := os.WriteFile(filepath.Join(dir, program), []byte(script), 0700); err != nil {
					t.Fatal(err)
				}
			}
			privateKey := filepath.Join(dir, "wireguard-key")
			if err := os.WriteFile(privateKey, []byte("test fixture"), 0600); err != nil {
				t.Fatal(err)
			}
			ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
			defer cancel()
			address := &net.TCPAddr{IP: net.IPv4(127, 0, 0, 1)}
			listener, err := net.ListenTCP("tcp4", address)
			if err != nil {
				t.Fatal(err)
			}
			defer listener.Close()
			_ = listener.SetDeadline(time.Now().Add(3 * time.Second))
			var errorOutput bytes.Buffer
			done := make(chan int, 1)
			go func() {
				done <- runWithContext(ctx, []string{
					"-serve", "-orchestrator", listener.Addr().String(), "-ca", ca, "-cert", cert,
					"-key", key, "-node-id", "exit-node", "-state-dir", filepath.Join(dir, "state"),
					"-wireguard-interface", "hkwg0", "-wireguard-private-key", privateKey,
					"-wireguard-cidr", "10.80.1.1/24", "-wireguard-endpoint", "192.168.50.1:51820",
					"-wireguard-netns", "isolated",
				}, io.Discard, &errorOutput)
			}()
			connection, err := listener.AcceptTCP()
			if err != nil {
				t.Fatalf("WireGuard agent never opened its control connection: %v", err)
			}
			defer connection.Close()
			if loseOwnership {
				if err := os.Truncate(link, 0); err != nil {
					t.Fatal(err)
				}
			} else {
				cancel()
			}
			select {
			case code := <-done:
				if code != 0 || (loseOwnership && !bytes.Contains(errorOutput.Bytes(), []byte("backend instance changed"))) {
					t.Fatalf("unexpected exit %d: %s", code, &errorOutput)
				}
			case <-time.After(3 * time.Second):
				t.Fatal("agent failed to exit")
			}
			if data, err := os.ReadFile(link); err != nil || len(data) != 0 {
				t.Fatalf("link remained after shutdown: %q %v", data, err)
			}
		})
	}
}
