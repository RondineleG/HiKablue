package agent

import (
	"bytes"
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"math"
	"net"
	"os"
	"path/filepath"
	"sync"
	"time"

	edgev1 "github.com/RondineleG/HiKablue/agent-go/gen/edge/v1"
	"google.golang.org/protobuf/proto"
)

// EngineHandler applies orchestrator commands to the Rust engine control
// socket. Command application is deliberately synchronous: the channel ACK
// is meaningful only after StagePeer+Activate or RevokePeer has completed.
type EngineHandler struct {
	Control         ControlClient
	MetricsSock     string
	ExpiryStatePath string

	// mu serializes peer operations with deadline updates, including local expiry.
	mu      sync.Mutex
	expires map[uint32]time.Time
}

type expiryStateFile struct {
	Peers map[uint32]time.Time `json:"peers"`
}

func NewEngineHandler(controlSock, metricsSock string) *EngineHandler {
	// Expiry persistence is explicit opt-in: callers must point
	// ExpiryStatePath at an agent-owned directory (see
	// PrepareExpiryStateDir). A sibling-of-the-socket default would write
	// state into a directory the agent may not own.
	return &EngineHandler{
		Control:     ControlClient{SocketPath: controlSock, Timeout: 2 * time.Second},
		MetricsSock: metricsSock,
		expires:     make(map[uint32]time.Time),
	}
}

// LoadExpiryState restores expiration deadlines owned by this control
// socket. Expired entries are deliberately kept: the expiry loop must remove
// their peers immediately even if the agent was offline at the deadline.
func (h *EngineHandler) LoadExpiryState() error {
	if h.ExpiryStatePath == "" {
		return nil
	}
	info, err := os.Stat(h.ExpiryStatePath)
	if errors.Is(err, os.ErrNotExist) {
		return nil
	}
	if err != nil {
		return fmt.Errorf("stat expiry state: %w", err)
	}
	if !info.Mode().IsRegular() {
		return fmt.Errorf("expiry state path is not a regular file")
	}
	raw, err := os.ReadFile(h.ExpiryStatePath)
	if err != nil {
		return fmt.Errorf("read expiry state: %w", err)
	}
	var state expiryStateFile
	if err := json.Unmarshal(raw, &state); err != nil {
		return fmt.Errorf("decode expiry state: %w", err)
	}
	for lab, expires := range state.Peers {
		if lab == 0 || expires.IsZero() {
			return fmt.Errorf("expiry state contains invalid peer %d", lab)
		}
	}
	h.mu.Lock()
	h.expires = make(map[uint32]time.Time, len(state.Peers))
	for lab, expires := range state.Peers {
		h.expires[lab] = expires
	}
	h.mu.Unlock()
	return nil
}

// PrepareExpiryStateDir provisions the agent-owned deadline directory.
// It is deliberately separate from the engine socket directory: connecting
// to a root-owned control socket must not require directory write access.
func PrepareExpiryStateDir(dir string) (string, error) {
	if dir == "" {
		return "", fmt.Errorf("expiry state directory is required")
	}
	if err := os.MkdirAll(dir, 0o700); err != nil {
		return "", fmt.Errorf("create expiry state directory: %w", err)
	}
	info, err := os.Stat(dir)
	if err != nil {
		return "", fmt.Errorf("stat expiry state directory: %w", err)
	}
	if !info.IsDir() {
		return "", fmt.Errorf("expiry state path %q is not a directory", dir)
	}
	if info.Mode().Perm()&0o077 != 0 {
		return "", fmt.Errorf("expiry state directory %q must be private (0700)", dir)
	}
	probe, err := os.CreateTemp(dir, ".write-test-*")
	if err != nil {
		return "", fmt.Errorf("expiry state directory is not writable: %w", err)
	}
	probeName := probe.Name()
	if err := probe.Close(); err != nil {
		_ = os.Remove(probeName)
		return "", fmt.Errorf("close expiry state write probe: %w", err)
	}
	if err := os.Remove(probeName); err != nil {
		return "", fmt.Errorf("remove expiry state write probe: %w", err)
	}
	return filepath.Join(dir, "expiry.json"), nil
}

func persistExpiryFile(path string, peers map[uint32]time.Time) error {
	if path == "" {
		return nil
	}
	raw, err := json.Marshal(expiryStateFile{Peers: peers})
	if err != nil {
		return err
	}
	return writePrivateState(path, raw)
}

func writePrivateState(path string, raw []byte) error {
	file, err := os.CreateTemp(filepath.Dir(path), ".expiry-*.tmp")
	if err != nil {
		return fmt.Errorf("write expiry state: %w", err)
	}
	tmp := file.Name()
	if _, err := file.Write(raw); err != nil {
		_ = file.Close()
		_ = os.Remove(tmp)
		return fmt.Errorf("write expiry state: %w", err)
	}
	if err := file.Sync(); err != nil {
		_ = file.Close()
		_ = os.Remove(tmp)
		return fmt.Errorf("sync expiry state: %w", err)
	}
	if err := file.Close(); err != nil {
		_ = os.Remove(tmp)
		return fmt.Errorf("close expiry state: %w", err)
	}
	dir, err := os.Open(filepath.Dir(path))
	if err != nil {
		_ = os.Remove(tmp)
		return fmt.Errorf("open expiry state directory: %w", err)
	}
	defer dir.Close()
	if err := os.Rename(tmp, path); err != nil {
		_ = os.Remove(tmp)
		return fmt.Errorf("replace expiry state: %w", err)
	}
	if err := dir.Sync(); err != nil {
		return fmt.Errorf("sync expiry state directory: %w", err)
	}
	return nil
}

// rememberExpiry and forgetExpiry require mu to be held.
func (h *EngineHandler) rememberExpiry(lab uint32, expires time.Time) error {
	next := make(map[uint32]time.Time, len(h.expires)+1)
	for id, deadline := range h.expires {
		next[id] = deadline
	}
	next[lab] = expires
	if err := persistExpiryFile(h.ExpiryStatePath, next); err != nil {
		return err
	}
	h.expires = next
	return nil
}

func (h *EngineHandler) forgetExpiry(lab uint32) error {
	next := make(map[uint32]time.Time, len(h.expires))
	for id, deadline := range h.expires {
		if id != lab {
			next[id] = deadline
		}
	}
	if err := persistExpiryFile(h.ExpiryStatePath, next); err != nil {
		return err
	}
	h.expires = next
	return nil
}

func validKeyMaterial(k *edgev1.PeerKeyMaterial) error {
	if k == nil {
		return fmt.Errorf("missing key_material")
	}
	if len(k.EgressKey) != 32 || len(k.IngressKey) != 32 {
		return fmt.Errorf("key material must contain two 32-byte direction keys")
	}
	if bytes.Equal(k.EgressKey, k.IngressKey) {
		return fmt.Errorf("egress_key and ingress_key must differ")
	}
	if k.SenderIndex == 0 || k.PeerIndex == 0 || k.SenderIndex == k.PeerIndex {
		return fmt.Errorf("sender_index and peer_index must be nonzero and distinct")
	}
	return nil
}

func validatePeer(p *edgev1.Peer) error {
	if p == nil {
		return fmt.Errorf("missing peer")
	}
	if p.SessionId == "" || p.LabSessionId == 0 {
		return fmt.Errorf("peer requires session_id and nonzero lab_session_id")
	}
	if ip := net.ParseIP(p.VirtualIp); ip == nil || ip.To4() == nil {
		return fmt.Errorf("peer virtual_ip %q is not IPv4", p.VirtualIp)
	}
	if p.ExpiresAt == nil || p.ExpiresAt.CheckValid() != nil {
		return fmt.Errorf("peer expires_at is missing or invalid")
	}
	return nil
}

// ProvisionPeer stages and activates the initial epoch. The Rust control
// boundary makes each op idempotent; together they are the atomic transition
// intended by one ProvisionPeer command for this milestone.
func (h *EngineHandler) ProvisionPeer(ctx context.Context, p *edgev1.ProvisionPeer) error {
	if p == nil {
		return fmt.Errorf("missing provision payload")
	}
	if err := validatePeer(p.Peer); err != nil {
		return err
	}
	if err := validKeyMaterial(p.KeyMaterial); err != nil {
		return err
	}
	km := p.KeyMaterial
	if km.KeyEpoch != p.Peer.KeyEpoch {
		return fmt.Errorf("key_material epoch %d does not match peer epoch %d", km.KeyEpoch, p.Peer.KeyEpoch)
	}
	lab := p.Peer.LabSessionId
	stage := map[string]any{
		"lab_session_id": lab,
		"virtual_ip":     p.Peer.VirtualIp,
		"key_epoch":      km.KeyEpoch,
		"sender_index":   km.SenderIndex,
		"peer_index":     km.PeerIndex,
		"egress_key":     hex.EncodeToString(km.EgressKey),
		"ingress_key":    hex.EncodeToString(km.IngressKey),
	}
	h.mu.Lock()
	defer h.mu.Unlock()
	// StagePeer already enables ingress. Persist first and keep the
	// deadline even if a socket response is lost after applying a command.
	if err := h.rememberExpiry(lab, p.Peer.ExpiresAt.AsTime()); err != nil {
		return fmt.Errorf("persist peer %d expiration: %w", lab, err)
	}
	if err := h.Control.Call(ctx, "StagePeer", stage, nil); err != nil {
		return fmt.Errorf("stage peer %d: %w", lab, err)
	}
	activate := map[string]any{"lab_session_id": lab, "key_epoch": km.KeyEpoch}
	if err := h.Control.Call(ctx, "Activate", activate, nil); err != nil {
		return fmt.Errorf("activate peer %d epoch %d: %w", lab, km.KeyEpoch, err)
	}
	return nil
}

func (h *EngineHandler) RevokePeer(ctx context.Context, p *edgev1.RevokePeer) error {
	if p == nil || p.LabSessionId == 0 {
		return fmt.Errorf("revoke requires nonzero lab_session_id")
	}
	h.mu.Lock()
	defer h.mu.Unlock()
	payload := map[string]any{"lab_session_id": p.LabSessionId}
	if err := h.Control.Call(ctx, "RevokePeer", payload, nil); err != nil {
		return fmt.Errorf("revoke peer %d: %w", p.LabSessionId, err)
	}
	if err := h.forgetExpiry(p.LabSessionId); err != nil {
		return fmt.Errorf("persist peer %d expiration removal: %w", p.LabSessionId, err)
	}
	return nil
}

// decodeSnapshot checks the exact serialized bytes before either backend can
// use the desired peer list.
func decodeSnapshot(p *edgev1.SyncState) (*edgev1.PeerList, error) {
	if p == nil || p.Snapshot == nil {
		return nil, fmt.Errorf("missing snapshot")
	}
	snap := p.Snapshot
	if int(snap.SerializedLength) != len(snap.PeerList) {
		return nil, fmt.Errorf("snapshot serialized_length %d != %d", snap.SerializedLength, len(snap.PeerList))
	}
	digest := sha256.Sum256(snap.PeerList)
	if !bytes.Equal(digest[:], snap.Sha256Digest) {
		return nil, fmt.Errorf("snapshot sha256 digest mismatch")
	}
	var list edgev1.PeerList
	if err := proto.Unmarshal(snap.PeerList, &list); err != nil {
		return nil, fmt.Errorf("decode snapshot peer_list: %w", err)
	}
	if int(snap.DeclaredPeerCount) != len(list.Peers) {
		return nil, fmt.Errorf("snapshot declared_peer_count %d != decoded %d", snap.DeclaredPeerCount, len(list.Peers))
	}
	desired := make(map[uint32]bool, len(list.Peers))
	for _, peer := range list.Peers {
		if err := validatePeer(peer); err != nil {
			return nil, fmt.Errorf("invalid snapshot peer: %w", err)
		}
		if desired[peer.LabSessionId] {
			return nil, fmt.Errorf("snapshot repeats lab_session_id %d", peer.LabSessionId)
		}
		desired[peer.LabSessionId] = true
	}

	return &list, nil
}

// SyncState reconciles drift without reconstructing keys from references.
func (h *EngineHandler) SyncState(ctx context.Context, p *edgev1.SyncState) error {
	list, err := decodeSnapshot(p)
	if err != nil {
		return err
	}
	desired := make(map[uint32]bool, len(list.Peers))
	for _, peer := range list.Peers {
		desired[peer.LabSessionId] = true
	}

	h.mu.Lock()
	defer h.mu.Unlock()
	current, err := h.Control.Sessions(ctx)
	if err != nil {
		return err
	}
	local := make(map[uint32]ControlPeer, len(current.Peers))
	for _, peer := range current.Peers {
		if peer.LabSessionID != 0 {
			local[peer.LabSessionID] = peer
		}
	}
	deletions := 0
	for lab := range local {
		if !desired[lab] {
			deletions++
		}
	}
	guarded := deletions*5 > len(local)
	if guarded && !p.Force {
		return fmt.Errorf("snapshot deletion guard: %d of %d local peers would be removed", deletions, len(local))
	}
	now := time.Now()
	for _, peer := range list.Peers {
		lab := peer.LabSessionId
		installed, exists := local[lab]
		if !exists {
			if now.Before(peer.ExpiresAt.AsTime()) {
				return fmt.Errorf("snapshot peer %d is missing locally; key material cannot be reconstructed", lab)
			}
			// The agent's offline expiry loop may already have removed this
			// peer before the control-plane reaper learns of the deadline.
			// That state is convergent: reconciliation must wait for the
			// revisioned RevokePeer command instead of rejecting every sync.
			continue
		}
		if !net.ParseIP(peer.VirtualIp).Equal(net.ParseIP(installed.VirtualIP)) {
			return fmt.Errorf("snapshot peer %d virtual IP does not match the engine", lab)
		}
		active := false
		for _, epoch := range installed.Epochs {
			if epoch.Role == "active" && epoch.KeyEpoch == peer.KeyEpoch {
				active = true
				break
			}
		}
		if !active {
			return fmt.Errorf("snapshot peer %d key epoch %d is not active in the engine", lab, peer.KeyEpoch)
		}
	}
	for _, peer := range list.Peers {
		lab := peer.LabSessionId
		if _, exists := local[lab]; !exists {
			continue
		}
		// Rehydrate the local expiration deadline after an agent restart.
		if err := h.rememberExpiry(lab, peer.ExpiresAt.AsTime()); err != nil {
			return fmt.Errorf("persist snapshot peer %d expiration: %w", lab, err)
		}
	}
	for lab := range local {
		if !desired[lab] {
			if err := h.Control.Call(ctx, "RevokePeer", map[string]any{"lab_session_id": lab}, nil); err != nil {
				return fmt.Errorf("remove extra peer %d: %w", lab, err)
			}
			if err := h.forgetExpiry(lab); err != nil {
				return fmt.Errorf("persist extra peer %d expiration removal: %w", lab, err)
			}
		}
	}
	return nil
}

func (h *EngineHandler) EngineHealthy() bool {
	ctx, cancel := context.WithTimeout(context.Background(), 300*time.Millisecond)
	defer cancel()
	_, err := FetchMetrics(ctx, h.MetricsSock)
	return err == nil
}

// HeartbeatSample reads health and counters from the same bounded socket call.
func (h *EngineHandler) HeartbeatSample(ctx context.Context) (bool, map[string]int64) {
	ctx, cancel := context.WithTimeout(ctx, 300*time.Millisecond)
	defer cancel()
	metrics, err := FetchMetrics(ctx, h.MetricsSock)
	if err != nil {
		return false, nil
	}
	return true, map[string]int64{
		"rx_bytes":     int64(min(metrics.RxBytes, math.MaxInt64)),
		"tx_bytes":     int64(min(metrics.TxBytes, math.MaxInt64)),
		"rx_pkts":      int64(min(metrics.RxPkts, math.MaxInt64)),
		"tx_pkts":      int64(min(metrics.TxPkts, math.MaxInt64)),
		"dropped_pkts": int64(min(metrics.DroppedPkts, math.MaxInt64)),
		"peers":        int64(min(metrics.Peers, math.MaxInt64)),
	}
}

// ExpireDuePeers enforces expiration locally while the node is offline from
// the control plane. Control-plane state convergence remains asynchronous:
// expiration moves the control-plane session to revoking, while this loop
// guarantees the data plane stops passing traffic at the deadline.
func (h *EngineHandler) ExpireDuePeers(ctx context.Context) {
	h.mu.Lock()
	defer h.mu.Unlock()

	now := time.Now()
	for lab, expires := range h.expires {
		if now.Before(expires) {
			continue
		}
		if err := h.Control.Call(ctx, "RevokePeer", map[string]any{"lab_session_id": lab}, nil); err == nil {
			_ = h.forgetExpiry(lab)
		}
	}
}

func (h *EngineHandler) RunExpiryLoop(ctx context.Context, interval time.Duration) {
	if interval <= 0 {
		interval = time.Second
	}
	ticker := time.NewTicker(interval)
	defer ticker.Stop()
	for {
		select {
		case <-ctx.Done():
			return
		case <-ticker.C:
			h.ExpireDuePeers(ctx)
		}
	}
}
