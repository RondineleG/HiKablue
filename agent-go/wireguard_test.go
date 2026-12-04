package agent

import (
	"context"
	"encoding/base64"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"

	edgev1 "github.com/RondineleG/HiKablue/agent-go/gen/edge/v1"
	"google.golang.org/protobuf/types/known/timestamppb"
)

type wireGuardTestDevice struct {
	present bool
	alias   string
	peers   map[string]string
	fail    string
	output  string
}

func wgTestKey(fill byte) string {
	bytes := make([]byte, 32)
	for i := range bytes {
		bytes[i] = fill
	}
	return base64.StdEncoding.EncodeToString(bytes)
}

func (d *wireGuardTestDevice) run(_ context.Context, program string, args ...string) ([]byte, error) {
	command := program + " " + strings.Join(args, " ")
	if d.fail == command {
		return nil, errors.New("injected tool failure")
	}
	switch {
	case command == "ip -json link show":
		if !d.present {
			return []byte("[]"), nil
		}
		return json.Marshal([]map[string]string{{"ifname": "hkwg0", "ifalias": d.alias}})
	case command == "ip link add dev hkwg0 type wireguard":
		d.present = true
		d.peers = make(map[string]string)
	case strings.HasPrefix(command, "ip link set dev hkwg0 alias "):
		d.alias = args[5]
	case command == "ip link delete dev hkwg0":
		d.present, d.alias, d.peers = false, "", nil
	case strings.HasPrefix(command, "wg set hkwg0 listen-port 51820 private-key "):
	case command == "ip address add 10.80.1.1/24 dev hkwg0":
	case command == "ip link set dev hkwg0 up":
	case command == "wg show hkwg0 public-key":
		return []byte(wgTestKey(1) + "\n"), nil
	case command == "wg show hkwg0 allowed-ips":
		if d.output != "" {
			return []byte(d.output), nil
		}
		var output strings.Builder
		for key, address := range d.peers {
			fmt.Fprintf(&output, "%s\t%s\n", key, address)
		}
		return []byte(output.String()), nil
	case strings.HasPrefix(command, "wg set hkwg0 peer ") && len(args) == 6 && args[4] == "allowed-ips":
		d.peers[args[3]] = args[5]
	case strings.HasPrefix(command, "wg set hkwg0 peer ") && len(args) == 5 && args[4] == "remove":
		delete(d.peers, args[3])
	default:
		return nil, fmt.Errorf("unexpected test command %s", command)
	}
	return nil, nil
}

func wgTestConfig(t *testing.T) WireGuardConfig {
	t.Helper()
	dir := t.TempDir()
	privateKey := filepath.Join(dir, "key")
	if err := os.WriteFile(privateKey, []byte("test-key"), 0600); err != nil {
		t.Fatal(err)
	}
	return WireGuardConfig{Interface: "hkwg0", CIDR: "10.80.1.1/24", Endpoint: "192.168.50.1:51820",
		PrivateKey: privateKey, StateDir: filepath.Join(dir, "state")}
}

func TestWireGuardOwnershipSurvivesAgentRestart(t *testing.T) {
	ctx := context.Background()
	cfg := wgTestConfig(t)
	device := &wireGuardTestDevice{present: true, alias: "foreign-link"}
	if _, err := startWireGuard(ctx, cfg, device.run); err == nil || !device.present {
		t.Fatal("an unrelated interface was adopted or removed")
	}
	device.present = false
	first, err := startWireGuard(ctx, cfg, device.run)
	if err != nil {
		t.Fatal(err)
	}
	firstID, registration := first.Registration()
	if registration.PublicKey != wgTestKey(1) || registration.Endpoint != cfg.Endpoint || !first.EngineHealthy() {
		t.Fatalf("unexpected registration %+v", registration)
	}
	if _, err := startWireGuard(ctx, cfg, device.run); err == nil {
		t.Fatal("a second agent acquired the interface lock")
	}
	device.peers[wgTestKey(2)] = "10.80.1.129/32"
	// Simulate process death after the kernel retained the link and its peers.
	if err := first.lock.Close(); err != nil {
		t.Fatal(err)
	}
	second, err := startWireGuard(ctx, cfg, device.run)
	if err != nil {
		t.Fatal(err)
	}
	secondID, _ := second.Registration()
	if secondID == firstID || len(device.peers) != 0 {
		t.Fatal("restart reused the backend identity or retained old peers")
	}
	if err := second.Close(); err != nil || device.present {
		t.Fatalf("owned interface was not cleaned up: %v", err)
	}
}

func TestWireGuardBackendChangeRequiresAConfirmedProbe(t *testing.T) {
	ctx := context.Background()
	device := &wireGuardTestDevice{}
	handler, err := startWireGuard(ctx, wgTestConfig(t), device.run)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { _ = handler.Close() })

	handler.command = func(context.Context, string, ...string) ([]byte, error) {
		return nil, context.DeadlineExceeded
	}
	if handler.EngineHealthy() || handler.BackendChanged(ctx) {
		t.Fatal("a timed-out probe must report unhealthy without restarting the backend")
	}
	handler.command = device.run
	if !handler.EngineHealthy() || handler.BackendChanged(ctx) {
		t.Fatal("the backend should recover after a successful ownership probe")
	}
	owner := device.alias
	device.alias = "replacement"
	if handler.EngineHealthy() || !handler.BackendChanged(ctx) {
		t.Fatal("the agent must stop after detecting a replacement")
	}
	device.alias = owner
	device.present = false
	if handler.EngineHealthy() || !handler.BackendChanged(ctx) {
		t.Fatal("the agent must stop after detecting a missing interface")
	}
}

func TestWireGuardHeartbeatAggregatesTransferCounters(t *testing.T) {
	handler := &WireGuardHandler{name: "hkwg0"}
	for _, test := range []struct {
		name string
		raw  string
		err  error
		want map[string]int64
	}{
		{"empty", "", nil, map[string]int64{"rx_bytes": 0, "tx_bytes": 0, "peers": 0}},
		{"two peers", wgTestKey(1) + "\t7\t13\n" + wgTestKey(2) + "\t5\t19\n", nil,
			map[string]int64{"rx_bytes": 12, "tx_bytes": 32, "peers": 2}},
		{"missing device", "", context.DeadlineExceeded, nil},
		{"invalid key", "invalid 5 10", nil, nil},
		{"invalid counter", wgTestKey(1) + " -1 0", nil, nil},
		{"overflow", wgTestKey(1) + " 9223372036854775807 1\n" + wgTestKey(2) + " 1 1", nil, nil},
	} {
		t.Run(test.name, func(t *testing.T) {
			handler.command = func(_ context.Context, tool string, args ...string) ([]byte, error) {
				if tool != "wg" || strings.Join(args, " ") != "show hkwg0 transfer" {
					t.Fatal("unexpected command", tool, args)
				}
				return []byte(test.raw), test.err
			}
			got := handler.HeartbeatMetrics(context.Background())
			if len(got) != len(test.want) || (got == nil) != (test.want == nil) {
				t.Fatalf("metrics = %v, want %v", got, test.want)
			}
			for key, want := range test.want {
				if value, exists := got[key]; !exists || value != want {
					t.Fatalf("metric %s = %v, want %v", key, value, want)
				}
			}
		})
	}
}

func TestWireGuardStartupRejectsBadConfigurationAndCleansPartialStart(t *testing.T) {
	ctx := context.Background()
	cfg := wgTestConfig(t)
	device := &wireGuardTestDevice{}
	invalid := cfg
	invalid.CIDR = "0.0.0.0/0"
	if _, err := StartWireGuard(ctx, invalid); err == nil {
		t.Fatal("accepted a default-route tunnel CIDR")
	}
	invalid = cfg
	invalid.Namespace = "unsafe/path"
	if _, err := StartWireGuard(ctx, invalid); err == nil {
		t.Fatal("accepted an invalid namespace")
	}
	invalid = cfg
	invalid.PrivateKey += ".missing"
	if _, err := startWireGuard(ctx, invalid, device.run); err == nil {
		t.Fatal("accepted an unavailable private key")
	}
	if err := os.Chmod(cfg.PrivateKey, 0644); err != nil {
		t.Fatal(err)
	}
	if _, err := startWireGuard(ctx, cfg, device.run); err == nil {
		t.Fatal("accepted a publicly readable private key")
	}
	if err := os.Chmod(cfg.PrivateKey, 0600); err != nil {
		t.Fatal(err)
	}
	for _, failure := range []string{
		"ip link add dev hkwg0 type wireguard",
		"ip address add 10.80.1.1/24 dev hkwg0",
		"ip link set dev hkwg0 up",
		"wg show hkwg0 public-key",
		"ip -json link show",
		"wg set hkwg0 listen-port 51820 private-key " + cfg.PrivateKey,
	} {
		device.fail = failure
		if _, err := startWireGuard(ctx, cfg, device.run); err == nil || device.present {
			t.Fatalf("%s: want failure without a leftover interface, got %v", failure, err)
		}
	}
	device.fail = ""
	for _, issue := range []struct{ name, mode string }{
		{"corrupt ownership record", "corrupt"},
		{"state directory readable by other users", "public"},
	} {
		t.Run(issue.name, func(t *testing.T) {
			cfg := wgTestConfig(t)
			if err := os.Mkdir(cfg.StateDir, 0700); err != nil {
				t.Fatal(err)
			}
			if issue.mode == "corrupt" {
				if err := os.WriteFile(filepath.Join(cfg.StateDir, "wireguard-hkwg0.json"), []byte("bad"), 0600); err != nil {
					t.Fatal(err)
				}
			} else if err := os.Chmod(cfg.StateDir, 0755); err != nil {
				t.Fatal(err)
			}
			if _, err := startWireGuard(ctx, cfg, device.run); err == nil {
				t.Fatal("unsafe ownership state was accepted")
			}
		})
	}
}

func wgTestPeer(id uint32, host string, fill byte) *edgev1.Peer {
	p := testPeer(id, 1)
	p.VirtualIp = host
	p.SessionId = fmt.Sprintf("wg-session-%d", id)
	p.KeyRef = wgTestKey(fill)
	return p
}

func TestWireGuardPeerLifecycleAndDeletionGuard(t *testing.T) {
	ctx := context.Background()
	cfg := wgTestConfig(t)
	device := &wireGuardTestDevice{}
	handler, err := startWireGuard(ctx, cfg, device.run)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { _ = handler.Close() })

	a := wgTestPeer(1, "10.80.1.129", 2)
	b := wgTestPeer(2, "10.80.1.130", 3)
	for _, p := range []*edgev1.Peer{a, b} {
		provision := &edgev1.ProvisionPeer{Peer: p}
		if err := handler.ProvisionPeer(ctx, provision); err != nil {
			t.Fatal(err)
		}
		if err := handler.ProvisionPeer(ctx, provision); err != nil {
			t.Fatalf("idempotent provision failed: %v", err)
		}
	}
	outsideCIDR := wgTestPeer(3, "10.80.2.1", 4)
	if err := handler.ProvisionPeer(ctx, &edgev1.ProvisionPeer{Peer: outsideCIDR}); err == nil {
		t.Fatal("allowed a virtual IP outside the configured tunnel")
	}
	differentSession := wgTestPeer(3, "10.80.1.131", 2)
	if err := handler.ProvisionPeer(ctx, &edgev1.ProvisionPeer{Peer: differentSession}); err == nil {
		t.Fatal("allowed the same public key in a different session")
	}
	if err := handler.ProvisionPeer(ctx, &edgev1.ProvisionPeer{Peer: a, KeyMaterial: &edgev1.PeerKeyMaterial{}}); err == nil {
		t.Fatal("accepted lab transport key material")
	}
	_, one := snapshotBytes(t, a)
	sync := &edgev1.SyncState{Snapshot: one}
	if err := handler.SyncState(ctx, nil); err == nil {
		t.Fatal("accepted a missing snapshot")
	}
	if err := handler.SyncState(ctx, sync); err == nil || len(device.peers) != 2 {
		t.Fatal("removed peers without crossing the deletion guard")
	}
	_, invalid := snapshotBytes(t, differentSession)
	if err := handler.SyncState(ctx, &edgev1.SyncState{Snapshot: invalid, Force: true}); err == nil {
		t.Fatal("forced snapshot bypassed peer validation")
	}
	if err := handler.RevokePeer(ctx, &edgev1.RevokePeer{LabSessionId: 1, SessionId: differentSession.SessionId}); err == nil {
		t.Fatal("revoked a session whose ID did not match")
	}
	sync.Force = true
	if err := handler.SyncState(ctx, sync); err != nil || len(device.peers) != 1 {
		t.Fatalf("authorized exact snapshot could not remove extra peer: %v", err)
	}
	if err := handler.RevokePeer(ctx, &edgev1.RevokePeer{LabSessionId: 2, SessionId: b.SessionId}); err != nil {
		t.Fatalf("retry of already removed peer failed: %v", err)
	}
	now := time.Now()
	a.ExpiresAt = timestamppb.New(now.Add(-time.Second))
	_, expired := snapshotBytes(t, a)
	if err := handler.SyncState(ctx, &edgev1.SyncState{Snapshot: expired}); err != nil {
		t.Fatal(err)
	}
	handler.expirePeers(ctx, now)
	if len(device.peers) != 0 {
		t.Fatal("offline expiry left a peer installed")
	}
	if err := handler.SyncState(ctx, &edgev1.SyncState{Snapshot: expired}); err != nil {
		t.Fatalf("reconciliation of a locally expired peer failed: %v", err)
	}
}

func TestWireGuardCommandReturnsOutputAndLimitsErrors(t *testing.T) {
	ctx := context.Background()
	if output, err := runWireGuardCommand(ctx, "sh", "-c", "printf 'test-output'"); err != nil || string(output) != "test-output" {
		t.Fatalf("got %q, %v", output, err)
	}
	if _, err := runWireGuardCommand(ctx, "sh", "-c", "exit 1"); err == nil {
		t.Fatal("failed command did not report an error")
	}
}

func TestWireGuardDoesNotConfirmUnobservedPeerChanges(t *testing.T) {
	ctx := context.Background()
	device := &wireGuardTestDevice{}
	handler, err := startWireGuard(ctx, wgTestConfig(t), device.run)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { _ = handler.Close() })
	peer := wgTestPeer(1, "10.80.1.129", 2)
	revocation := &edgev1.RevokePeer{LabSessionId: 1, SessionId: peer.SessionId}
	if err := handler.RevokePeer(ctx, nil); err == nil {
		t.Fatal("accepted a missing revocation")
	}
	expired := wgTestPeer(1, peer.VirtualIp, 2)
	expired.ExpiresAt = timestamppb.New(time.Now().Add(-time.Second))
	if err := handler.ProvisionPeer(ctx, &edgev1.ProvisionPeer{Peer: expired}); err == nil {
		t.Fatal("accepted an expired peer")
	}
	for _, key := range []string{"not base64", wgTestKey(0)} {
		invalid := wgTestPeer(1, peer.VirtualIp, 2)
		invalid.KeyRef = key
		if err := handler.ProvisionPeer(ctx, &edgev1.ProvisionPeer{Peer: invalid}); err == nil {
			t.Fatal("accepted an invalid public key")
		}
	}
	device.fail = "wg set hkwg0 peer " + peer.KeyRef + " allowed-ips " + peer.VirtualIp + "/32"
	if err := handler.ProvisionPeer(ctx, &edgev1.ProvisionPeer{Peer: peer}); err == nil {
		t.Fatal("confirmed a kernel apply failure")
	}
	device.fail = ""
	device.output = peer.KeyRef + "\t10.80.1.200/32"
	if err := handler.ProvisionPeer(ctx, &edgev1.ProvisionPeer{Peer: peer}); err == nil {
		t.Fatal("confirmed a different IP from the kernel")
	}
	device.output = "unparseable peer listing"
	if err := handler.ProvisionPeer(ctx, &edgev1.ProvisionPeer{Peer: peer}); err == nil {
		t.Fatal("confirmed an unparseable kernel listing")
	}
	device.output = peer.KeyRef + "\t" + peer.VirtualIp + "/32"
	if err := handler.RevokePeer(ctx, revocation); err == nil {
		t.Fatal("confirmed revocation while the peer was still observed")
	}
	device.output = ""
	if err := handler.RevokePeer(ctx, revocation); err != nil || len(handler.peers) != 0 {
		t.Fatalf("retry did not confirm removal: %v", err)
	}
}
