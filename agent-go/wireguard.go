package agent

import (
	"context"
	"crypto/rand"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"math"
	"net"
	"net/netip"
	"os"
	"os/exec"
	"path/filepath"
	"regexp"
	"strconv"
	"strings"
	"sync"
	"syscall"
	"time"

	edgev1 "github.com/RondineleG/HiKablue/agent-go/gen/edge/v1"
)

type WireGuardConfig struct {
	Interface  string
	PrivateKey string
	CIDR       string
	Endpoint   string
	StateDir   string
	Namespace  string
	Egress     string
}

type wireGuardPeer struct {
	session string
	key     string
	address string
	epoch   uint64
	expires time.Time
}

// WireGuardHandler manages one dedicated kernel interface. The state lock
// serializes successive agent processes and the link alias identifies the
// previous owned interface after an unclean shutdown.
type WireGuardHandler struct {
	name       string
	subnet     netip.Prefix
	identity   string
	forwarding bool
	advertise  *edgev1.WireGuardEndpoint
	lock       *os.File
	command    func(context.Context, string, ...string) ([]byte, error)
	mu         sync.Mutex
	peers      map[uint32]wireGuardPeer
}

var wireGuardIfName = regexp.MustCompile(`^[a-zA-Z][a-zA-Z0-9_-]{0,14}$`)

func StartWireGuard(ctx context.Context, cfg WireGuardConfig) (*WireGuardHandler, error) {
	if cfg.Namespace == "" {
		return startWireGuard(ctx, cfg, runWireGuardCommand)
	}
	if !wireGuardIfName.MatchString(cfg.Namespace) {
		return nil, fmt.Errorf("invalid WireGuard network namespace")
	}
	return startWireGuard(ctx, cfg, func(ctx context.Context, program string, args ...string) ([]byte, error) {
		return runWireGuardCommand(ctx, "ip", append([]string{"netns", "exec", cfg.Namespace, program}, args...)...)
	})
}

func runWireGuardCommand(ctx context.Context, program string, args ...string) ([]byte, error) {
	ctx, cancel := context.WithTimeout(ctx, 2*time.Second)
	defer cancel()
	output, err := exec.CommandContext(ctx, program, args...).CombinedOutput()
	if err != nil {
		return nil, fmt.Errorf("%s failed: %w: %s", program, err, strings.TrimSpace(string(output)))
	}
	return output, nil
}

func startWireGuard(ctx context.Context, cfg WireGuardConfig,
	command func(context.Context, string, ...string) ([]byte, error)) (*WireGuardHandler, error) {
	cidr, cidrErr := netip.ParsePrefix(cfg.CIDR)
	endpoint, endpointErr := netip.ParseAddrPort(cfg.Endpoint)
	if !wireGuardIfName.MatchString(cfg.Interface) || cidrErr != nil || !cidr.Addr().Is4() || !cidr.Addr().IsGlobalUnicast() ||
		cidr.Bits() < 1 || cidr.Bits() > 30 ||
		endpointErr != nil || !endpoint.Addr().Is4() || !endpoint.Addr().IsGlobalUnicast() || endpoint.Port() == 0 {
		return nil, fmt.Errorf("WireGuard requires an interface name, private IPv4 tunnel CIDR and IPv4 endpoint")
	}
	if cfg.Egress != "" && (!wireGuardIfName.MatchString(cfg.Egress) || cfg.Egress == cfg.Interface || cfg.Egress == "lo") {
		return nil, fmt.Errorf("WireGuard egress must name a separate IPv4 interface")
	}
	keyInfo, err := os.Stat(cfg.PrivateKey)
	if err != nil {
		return nil, fmt.Errorf("read WireGuard private key: %w", err)
	}
	if !keyInfo.Mode().IsRegular() || keyInfo.Mode().Perm()&0077 != 0 {
		return nil, fmt.Errorf("WireGuard private key must be an owner-only regular file")
	}
	if _, err := PrepareExpiryStateDir(cfg.StateDir); err != nil {
		return nil, err
	}
	state := filepath.Join(cfg.StateDir, "wireguard-"+cfg.Interface+".json")
	lock, err := os.OpenFile(state+".lock", os.O_CREATE|os.O_RDWR|syscall.O_NOFOLLOW, 0600)
	if err != nil {
		return nil, err
	}
	if err := syscall.Flock(int(lock.Fd()), syscall.LOCK_EX|syscall.LOCK_NB); err != nil {
		_ = lock.Close()
		return nil, fmt.Errorf("WireGuard interface already managed by another agent: %w", err)
	}

	h := &WireGuardHandler{name: cfg.Interface, subnet: cidr, command: command, lock: lock, peers: make(map[uint32]wireGuardPeer)}
	started := false
	defer func() {
		if !started {
			_ = h.Close()
		}
	}()
	rawState, err := os.ReadFile(state)
	if err != nil && !os.IsNotExist(err) {
		return nil, err
	}
	// This interface can survive SIGKILL. A new owner may remove it
	// only when its alias matches a private, persistent ownership record.
	var ownership struct {
		Identity   string
		Forwarding bool
	}
	if rawState != nil {
		if err := json.Unmarshal(rawState, &ownership); err != nil {
			return nil, err
		}
	}
	alias, err := h.linkAlias(ctx)
	if err != nil {
		return nil, err
	}
	if alias != nil {
		if ownership.Identity == "" || *alias != wireGuardLinkAlias(ownership.Identity) {
			return nil, fmt.Errorf("WireGuard interface %s already exists and is not owned by this state directory", h.name)
		}
		if _, err := command(ctx, "ip", "link", "delete", "dev", h.name); err != nil {
			return nil, err
		}
	}
	if ownership.Forwarding {
		if err := h.clearFirewall(ctx, ownership.Identity); err != nil {
			return nil, err
		}
	}
	if cfg.Egress != "" {
		forwarding, err := command(ctx, "sysctl", "-n", "net.ipv4.conf."+cfg.Egress+".forwarding")
		if err != nil {
			return nil, err
		}
		if strings.TrimSpace(string(forwarding)) != "1" {
			return nil, fmt.Errorf("enable IPv4 forwarding on the WireGuard egress %s before starting the agent", cfg.Egress)
		}
	}
	instance := make([]byte, 16)
	if _, err := rand.Read(instance); err != nil {
		return nil, err
	}
	identity := hex.EncodeToString(instance)
	ownership.Identity = identity
	ownership.Forwarding = cfg.Egress != ""
	encoded, err := json.Marshal(ownership)
	if err != nil {
		return nil, err
	}
	if err := writePrivateState(state, encoded); err != nil {
		return nil, err
	}
	if _, err := command(ctx, "ip", "link", "add", "dev", h.name, "type", "wireguard"); err != nil {
		return nil, err
	}
	if _, err := command(ctx, "ip", "link", "set", "dev", h.name, "alias", wireGuardLinkAlias(identity)); err != nil {
		_, _ = command(context.Background(), "ip", "link", "delete", "dev", h.name)
		return nil, err
	}
	h.identity = identity
	if _, err := command(ctx, "wg", "set", h.name, "listen-port", strconv.Itoa(int(endpoint.Port())),
		"private-key", cfg.PrivateKey); err != nil {
		return nil, err
	}
	if _, err := command(ctx, "ip", "address", "add", cidr.String(), "dev", h.name); err != nil {
		return nil, err
	}
	if cfg.Egress != "" {
		h.forwarding = true
		if err := h.startForwarding(ctx, cfg.Egress); err != nil {
			return nil, err
		}
	}
	if _, err := command(ctx, "ip", "link", "set", "dev", h.name, "up"); err != nil {
		return nil, err
	}
	publicKey, err := command(ctx, "wg", "show", h.name, "public-key")
	if err != nil {
		return nil, err
	}
	key := strings.TrimSpace(string(publicKey))
	if !validWireGuardKey(key) {
		return nil, fmt.Errorf("WireGuard interface has no valid public key")
	}
	h.advertise = &edgev1.WireGuardEndpoint{PublicKey: key, Endpoint: endpoint.String(), TunnelCidr: cidr.String()}
	started = true
	return h, nil
}

func wireGuardLinkAlias(identity string) string { return "hikablue-wireguard:" + identity }

func (h *WireGuardHandler) linkAlias(ctx context.Context) (*string, error) {
	raw, err := h.command(ctx, "ip", "-json", "link", "show")
	if err != nil {
		return nil, err
	}
	var links []struct {
		Name  string `json:"ifname"`
		Alias string `json:"ifalias"`
	}
	if err := json.Unmarshal(raw, &links); err != nil {
		return nil, err
	}
	for _, link := range links {
		if link.Name == h.name {
			return &link.Alias, nil
		}
	}
	return nil, nil
}

func (h *WireGuardHandler) Close() error {
	defer h.lock.Close()
	if h.identity == "" {
		return nil
	}
	ctx := context.Background()
	linkErr := h.closeInterface(ctx)
	if h.forwarding {
		if err := h.clearFirewall(ctx, h.identity); err != nil {
			if linkErr != nil {
				return fmt.Errorf("close WireGuard interface: %v; remove firewall: %w", linkErr, err)
			}
			return err
		}
	}
	return linkErr
}

func (h *WireGuardHandler) closeInterface(ctx context.Context) error {
	alias, err := h.linkAlias(ctx)
	if err != nil {
		return err
	}
	if alias == nil {
		return nil
	}
	if *alias != wireGuardLinkAlias(h.identity) {
		return fmt.Errorf("WireGuard interface %s ownership changed", h.name)
	}
	_, err = h.command(ctx, "ip", "link", "delete", "dev", h.name)
	return err
}

func (h *WireGuardHandler) Registration() (string, *edgev1.WireGuardEndpoint) {
	return h.identity, h.advertise
}

func validWireGuardKey(key string) bool {
	raw, err := base64.StdEncoding.DecodeString(key)
	if err != nil || len(raw) != 32 || base64.StdEncoding.EncodeToString(raw) != key {
		return false
	}
	for _, b := range raw {
		if b != 0 {
			return true
		}
	}
	return false
}

func (h *WireGuardHandler) parsePeer(p *edgev1.Peer) (wireGuardPeer, error) {
	if err := validatePeer(p); err != nil {
		return wireGuardPeer{}, err
	}
	ip := netip.MustParseAddr(net.ParseIP(p.VirtualIp).To4().String())
	if !ip.IsGlobalUnicast() || !h.subnet.Contains(ip) || ip == h.subnet.Addr() ||
		!validWireGuardKey(p.KeyRef) || p.KeyEpoch == 0 {
		return wireGuardPeer{}, fmt.Errorf("WireGuard peer requires an assigned tunnel IPv4 address, public key and positive epoch")
	}
	return wireGuardPeer{session: p.SessionId, key: p.KeyRef, address: ip.String() + "/32",
		epoch: p.KeyEpoch, expires: p.ExpiresAt.AsTime()}, nil
}

func (h *WireGuardHandler) appliedPeers(ctx context.Context) (map[string]string, error) {
	raw, err := h.command(ctx, "wg", "show", h.name, "allowed-ips")
	if err != nil {
		return nil, err
	}
	peers := make(map[string]string)
	for _, line := range strings.Split(strings.TrimSpace(string(raw)), "\n") {
		if line == "" {
			continue
		}
		key, addresses, found := strings.Cut(line, "\t")
		if !found || !validWireGuardKey(key) {
			return nil, fmt.Errorf("invalid WireGuard peer listing")
		}
		peers[key] = addresses
	}
	return peers, nil
}

func (h *WireGuardHandler) ProvisionPeer(ctx context.Context, p *edgev1.ProvisionPeer) error {
	if p == nil || p.KeyMaterial != nil {
		return fmt.Errorf("WireGuard provisioning accepts public keys only")
	}
	peer, err := h.parsePeer(p.Peer)
	if err != nil {
		return err
	}
	if !time.Now().Before(peer.expires) {
		return fmt.Errorf("WireGuard peer has already expired")
	}
	h.mu.Lock()
	defer h.mu.Unlock()
	id := p.Peer.LabSessionId
	for existingID, existing := range h.peers {
		if existingID == id {
			if existing.key != peer.key || existing.address != peer.address ||
				existing.session != peer.session || existing.epoch != peer.epoch {
				return fmt.Errorf("WireGuard peer %d conflicts with the existing session", id)
			}
		} else if existing.key == peer.key || existing.address == peer.address {
			return fmt.Errorf("WireGuard key or address is already assigned")
		}
	}
	h.peers[id] = peer
	if _, err := h.command(ctx, "wg", "set", h.name, "peer", peer.key, "allowed-ips", peer.address); err != nil {
		return err
	}
	applied, err := h.appliedPeers(ctx)
	if err != nil {
		return err
	}
	if applied[peer.key] != peer.address {
		return fmt.Errorf("WireGuard peer did not install the assigned address")
	}
	return nil
}

func (h *WireGuardHandler) removePeer(ctx context.Context, key string) error {
	if _, err := h.command(ctx, "wg", "set", h.name, "peer", key, "remove"); err != nil {
		return err
	}
	applied, err := h.appliedPeers(ctx)
	if err != nil {
		return err
	}
	if _, exists := applied[key]; exists {
		return fmt.Errorf("WireGuard peer survived removal")
	}
	return nil
}

func (h *WireGuardHandler) RevokePeer(ctx context.Context, p *edgev1.RevokePeer) error {
	if p == nil || p.LabSessionId == 0 {
		return fmt.Errorf("revoke requires nonzero lab_session_id")
	}
	h.mu.Lock()
	defer h.mu.Unlock()
	peer, exists := h.peers[p.LabSessionId]
	if !exists {
		return nil
	}
	if peer.session != p.SessionId {
		return fmt.Errorf("WireGuard revocation session does not match installed peer")
	}
	if err := h.removePeer(ctx, peer.key); err != nil {
		return err
	}
	delete(h.peers, p.LabSessionId)
	return nil
}

func (h *WireGuardHandler) SyncState(ctx context.Context, p *edgev1.SyncState) error {
	list, err := decodeSnapshot(p)
	if err != nil {
		return err
	}
	h.mu.Lock()
	defer h.mu.Unlock()
	applied, err := h.appliedPeers(ctx)
	if err != nil {
		return err
	}
	desired := make(map[uint32]wireGuardPeer, len(list.Peers))
	keys := make(map[string]bool, len(list.Peers))
	now := time.Now()
	for _, input := range list.Peers {
		peer, err := h.parsePeer(input)
		if err != nil {
			return err
		}
		installed, exists := h.peers[input.LabSessionId]
		if !exists && !now.Before(peer.expires) {
			continue
		}
		if !exists || keys[peer.key] || installed.key != peer.key || installed.epoch != peer.epoch ||
			installed.session != peer.session || applied[peer.key] != peer.address {
			return fmt.Errorf("WireGuard snapshot peer %d does not match the installed peer", input.LabSessionId)
		}
		keys[peer.key] = true
		desired[input.LabSessionId] = peer
	}
	var extra []string
	for key := range applied {
		if !keys[key] {
			extra = append(extra, key)
		}
	}
	if len(extra)*5 > len(applied) && !p.Force {
		return fmt.Errorf("snapshot deletion guard: %d of %d local peers would be removed", len(extra), len(applied))
	}
	for _, key := range extra {
		if err := h.removePeer(ctx, key); err != nil {
			return err
		}
	}
	h.peers = desired
	return nil
}

func (h *WireGuardHandler) EngineHealthy() bool {
	owned, err := h.ownsInterface(context.Background())
	return err == nil && owned
}

// HeartbeatMetrics reads aggregate counters without asking wg to print keys other
// than the peer public keys used to identify rows. Counters reset with the backend.
func (h *WireGuardHandler) HeartbeatMetrics(ctx context.Context) map[string]int64 {
	raw, err := h.command(ctx, "wg", "show", h.name, "transfer")
	if err != nil {
		return nil
	}
	var rx, tx, peers int64
	for _, line := range strings.Split(strings.TrimSpace(string(raw)), "\n") {
		if line == "" {
			continue
		}
		fields := strings.Fields(line)
		if len(fields) != 3 || !validWireGuardKey(fields[0]) {
			return nil
		}
		read, readErr := strconv.ParseInt(fields[1], 10, 64)
		written, writeErr := strconv.ParseInt(fields[2], 10, 64)
		if readErr != nil || writeErr != nil || read < 0 || written < 0 ||
			read > math.MaxInt64-rx || written > math.MaxInt64-tx {
			return nil
		}
		rx += read
		tx += written
		peers++
	}
	return map[string]int64{"rx_bytes": rx, "tx_bytes": tx, "peers": peers}
}

// BackendChanged reports a missing or replaced interface after a successful probe.
func (h *WireGuardHandler) BackendChanged(ctx context.Context) bool {
	owned, err := h.ownsInterface(ctx)
	return err == nil && !owned
}

func (h *WireGuardHandler) ownsInterface(ctx context.Context) (bool, error) {
	ctx, cancel := context.WithTimeout(ctx, 300*time.Millisecond)
	defer cancel()
	alias, err := h.linkAlias(ctx)
	return alias != nil && *alias == wireGuardLinkAlias(h.identity), err
}

func (h *WireGuardHandler) RunExpiryLoop(ctx context.Context, interval time.Duration) {
	ticker := time.NewTicker(interval)
	defer ticker.Stop()
	for {
		select {
		case <-ctx.Done():
			return
		case now := <-ticker.C:
			h.expirePeers(ctx, now)
		}
	}
}

func (h *WireGuardHandler) expirePeers(ctx context.Context, now time.Time) {
	h.mu.Lock()
	defer h.mu.Unlock()
	for id, peer := range h.peers {
		if !now.Before(peer.expires) && h.removePeer(ctx, peer.key) == nil {
			delete(h.peers, id)
		}
	}
}
