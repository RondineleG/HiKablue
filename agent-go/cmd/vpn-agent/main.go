// vpn-agent is the node agent. Without -serve it preserves the milestone-1
// one-shot metrics behavior; with -serve it owns the gRPC NodeChannel and
// applies commands to the Rust engine control socket.
package main

import (
	"context"
	"encoding/json"
	"flag"
	"fmt"
	"io"
	"os"
	"os/signal"
	"syscall"
	"time"

	agent "github.com/RondineleG/HiKablue/agent-go"
	"github.com/RondineleG/HiKablue/agent-go/pkg/orchestrator"
)

const (
	reconnectInitialDelay = 500 * time.Millisecond
	reconnectMaxDelay     = 10 * time.Second
	reconnectStableAfter  = 4 * time.Second
)

func reconnectDelays(current time.Duration, establishedAt, endedAt time.Time) (delay, next time.Duration) {
	if !establishedAt.IsZero() && endedAt.Sub(establishedAt) >= reconnectStableAfter {
		return reconnectInitialDelay, reconnectInitialDelay
	}
	if current <= 0 || current > reconnectMaxDelay {
		current = reconnectInitialDelay
	}
	next = current * 2
	if next > reconnectMaxDelay {
		next = reconnectMaxDelay
	}
	return current, next
}

func watchBackendInstance(ctx context.Context, control agent.ControlClient, want string) bool {
	ticker := time.NewTicker(500 * time.Millisecond)
	defer ticker.Stop()
	for {
		select {
		case <-ctx.Done():
			return false
		case <-ticker.C:
		}
		sessions, err := control.Sessions(ctx)
		if err != nil {
			continue
		}
		if sessions.BackendInstanceID != "" && sessions.BackendInstanceID != want {
			return true
		}
	}
}

func main() {
	os.Exit(run(os.Args[1:], os.Stdout, os.Stderr))
}

func run(args []string, stdout, stderr io.Writer) int {
	return runWithContext(context.Background(), args, stdout, stderr)
}

func runWithContext(parent context.Context, args []string, stdout, stderr io.Writer) (exitCode int) {
	fs := flag.NewFlagSet("vpn-agent", flag.ContinueOnError)
	fs.SetOutput(stderr)
	sock := fs.String("metrics-sock", "/run/vpn/engine.sock", "engine metrics Unix socket")
	controlSock := fs.String("control-sock", "/run/vpn/control.sock", "engine control Unix socket")
	timeout := fs.Duration("timeout", 2*time.Second, "collection deadline")
	serve := fs.Bool("serve", false, "run the orchestration channel instead of one metrics fetch")
	address := fs.String("orchestrator", "127.0.0.1:7443", "control plane gRPC host:port")
	caPath := fs.String("ca", "", "lab CA certificate PEM")
	certPath := fs.String("cert", "", "node client certificate PEM")
	keyPath := fs.String("key", "", "node client private key PEM")
	nodeID := fs.String("node-id", "", "SPIFFE node id embedded in the node certificate")
	agentVersion := fs.String("agent-version", "dev", "agent version reported on NodeRegister")
	stateDir := fs.String("state-dir", "/run/vpn/agent-state", "private writable directory for agent expiry state")
	wireGuardInterface := fs.String("wireguard-interface", "", "dedicated WireGuard interface name for -serve")
	wireGuardKey := fs.String("wireguard-private-key", "", "owner-only file containing the node WireGuard private key")
	wireGuardCIDR := fs.String("wireguard-cidr", "", "node IPv4 address and CIDR on the WireGuard tunnel")
	wireGuardEndpoint := fs.String("wireguard-endpoint", "", "advertised IPv4 address and UDP listen port")
	wireGuardNamespace := fs.String("wireguard-netns", "", "isolated lab namespace for WireGuard operations")
	wireGuardEgress := fs.String("wireguard-egress", "", "dedicated IPv4 egress device for WireGuard forwarding and NAT")
	if err := fs.Parse(args); err != nil {
		if err == flag.ErrHelp {
			return 0
		}
		return 2
	}

	if !*serve {
		ctx, cancel := context.WithTimeout(context.Background(), *timeout)
		defer cancel()
		m, err := agent.FetchMetrics(ctx, *sock)
		if err != nil {
			fmt.Fprintln(stderr, "vpn-agent:", err)
			return 1
		}
		out, _ := json.Marshal(m)
		fmt.Fprintln(stdout, string(out))
		return 0
	}

	if *nodeID == "" || *caPath == "" || *certPath == "" || *keyPath == "" {
		fmt.Fprintln(stderr, "vpn-agent: -serve requires -node-id, -ca, -cert and -key")
		return 2
	}

	ctx, stop := signal.NotifyContext(parent, os.Interrupt, syscall.SIGTERM)
	defer stop()
	cfg := orchestrator.Config{
		Address:           *address,
		CaPath:            *caPath,
		CertPath:          *certPath,
		KeyPath:           *keyPath,
		NodeId:            *nodeID,
		AgentVersion:      *agentVersion,
		HeartbeatInterval: 2 * time.Second,
	}
	var handler orchestrator.Handler
	var runExpiry func(context.Context, time.Duration)
	var watch func(context.Context) bool
	if *wireGuardInterface != "" {
		wg, err := agent.StartWireGuard(ctx, agent.WireGuardConfig{
			Interface: *wireGuardInterface, PrivateKey: *wireGuardKey, CIDR: *wireGuardCIDR,
			Endpoint: *wireGuardEndpoint, StateDir: *stateDir, Namespace: *wireGuardNamespace,
			Egress: *wireGuardEgress,
		})
		if err != nil {
			fmt.Fprintln(stderr, "vpn-agent: initialize WireGuard:", err)
			return 1
		}
		defer func() {
			if err := wg.Close(); err != nil {
				fmt.Fprintln(stderr, "vpn-agent: clean up WireGuard:", err)
				exitCode = 1
			}
		}()
		handler = wg
		runExpiry = wg.RunExpiryLoop
		cfg.BackendInstanceId, cfg.WireGuard = wg.Registration()
		watch = func(ctx context.Context) bool {
			ticker := time.NewTicker(500 * time.Millisecond)
			defer ticker.Stop()
			for {
				select {
				case <-ctx.Done():
					return false
				case <-ticker.C:
					if wg.BackendChanged(ctx) {
						return ctx.Err() == nil
					}
				}
			}
		}
	} else {
		if *wireGuardKey != "" || *wireGuardCIDR != "" || *wireGuardEndpoint != "" || *wireGuardNamespace != "" || *wireGuardEgress != "" {
			fmt.Fprintln(stderr, "vpn-agent: WireGuard options require -wireguard-interface")
			return 2
		}
		expiryStatePath, err := agent.PrepareExpiryStateDir(*stateDir)
		if err != nil {
			fmt.Fprintln(stderr, "vpn-agent:", err)
			return 1
		}
		control := agent.ControlClient{SocketPath: *controlSock, Timeout: 2 * time.Second}
		sessions, err := control.Sessions(ctx)
		if err != nil {
			fmt.Fprintln(stderr, "vpn-agent: read engine backend instance:", err)
			return 1
		}
		engine := agent.NewEngineHandler(*controlSock, *sock)
		engine.ExpiryStatePath = expiryStatePath
		if err := engine.LoadExpiryState(); err != nil {
			fmt.Fprintln(stderr, "vpn-agent: load expiry state:", err)
			return 1
		}
		cfg.BackendInstanceId = sessions.BackendInstanceID
		handler = engine
		runExpiry = engine.RunExpiryLoop
		watch = func(ctx context.Context) bool {
			return watchBackendInstance(ctx, control, cfg.BackendInstanceId)
		}
	}
	cfg.ReplayState = orchestrator.NewReplayState(cfg.NodeId, cfg.BackendInstanceId)

	runCtx, cancelRun := context.WithCancel(ctx)
	expiryDone := make(chan struct{})
	go func() {
		defer close(expiryDone)
		runExpiry(runCtx, 500*time.Millisecond)
	}()
	backendChanged := make(chan bool)
	go func() {
		changed := watch(runCtx)
		cancelRun()
		backendChanged <- changed
	}()
	defer func() {
		cancelRun()
		<-expiryDone
		if <-backendChanged {
			fmt.Fprintln(stderr, "vpn-agent: engine backend instance changed; exiting for supervised restart")
		}
	}()

	backoff := reconnectInitialDelay
	for runCtx.Err() == nil {
		conn, err := orchestrator.Dial(runCtx, cfg)
		establishedAt := time.Time{}
		if err != nil {
			fmt.Fprintln(stderr, "vpn-agent:", err)
		} else {
			channel := orchestrator.NewChannel(cfg, handler)
			err = channel.Run(runCtx, conn)
			establishedAt = channel.EstablishedAt()
			_ = conn.Close()
			if runCtx.Err() != nil {
				return 0
			}
			fmt.Fprintln(stderr, "vpn-agent: NodeChannel ended:", err)
		}
		delay, next := reconnectDelays(backoff, establishedAt, time.Now())
		select {
		case <-runCtx.Done():
			return 0
		case <-time.After(delay):
		}
		backoff = next
	}
	return 0
}
