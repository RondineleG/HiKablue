package agent

import (
	"context"
	"fmt"
	"strings"
	"testing"
)

type forwardingTestDevice struct {
	wireGuardTestDevice
	table         string
	owner         string
	rules         string
	hasForwarding bool
	brokenMTU     bool
}

func (d *forwardingTestDevice) run(ctx context.Context, command string, args ...string) ([]byte, error) {
	joined := strings.Join(args, " ")
	switch {
	case command == "sysctl" && strings.HasSuffix(joined, ".forwarding"):
		if d.hasForwarding {
			return []byte("1\n"), nil
		}
		return []byte("0\n"), nil
	case command == "ip" && joined == "link set dev hkwg0 mtu 1400":
		if d.brokenMTU {
			return nil, fmt.Errorf("could not apply MTU")
		}
		return nil, nil
	case command == "nft" && joined == "-j list tables":
		if d.table == "" {
			return []byte(`{"nftables":[]}`), nil
		}
		return []byte(fmt.Sprintf(`{"nftables":[{"table":{"family":"ip","name":%q}}]}`, d.table)), nil
	case command == "nft" && joined == "-j list table ip "+d.table:
		return []byte(fmt.Sprintf(`{"nftables":[{"chain":{"family":"ip","table":%q,"name":%q}}]}`, d.table, d.owner)), nil
	case command == "nft" && strings.HasPrefix(joined, "create table ip "):
		fields := strings.Fields(joined)
		d.table = strings.TrimSuffix(fields[3], ";")
		d.owner = strings.TrimSuffix(fields[8], ";")
		d.rules = joined
		return nil, nil
	case command == "nft" && joined == "delete table ip "+d.table:
		d.table, d.owner = "", ""
		return nil, nil
	default:
		return d.wireGuardTestDevice.run(ctx, command, args...)
	}
}

func TestWireGuardForwardingReclaimsOwnedTableAndRestrictsRules(t *testing.T) {
	ctx := context.Background()
	cfg := wgTestConfig(t)
	cfg.Egress = "egress0"
	device := &forwardingTestDevice{hasForwarding: true}
	first, err := startWireGuard(ctx, cfg, device.run)
	if err != nil {
		t.Fatal(err)
	}
	firstOwner := device.owner
	for _, rule := range []string{
		`iifname "hkwg0" oifname "egress0" ip saddr 10.80.1.0/24 masquerade`,
		`iifname "egress0" oifname "hkwg0" ip daddr 10.80.1.0/24 ct state { established, related } accept`,
		`iifname "hkwg0" counter drop`,
		`oifname "hkwg0" drop`,
	} {
		if !strings.Contains(device.rules, rule) {
			t.Fatalf("missing %q", rule)
		}
	}
	if strings.Count(device.rules, "maxseg size set 1360") != 2 {
		t.Fatal("both forwarding directions must cap TCP MSS")
	}
	if err := first.lock.Close(); err != nil {
		t.Fatal(err)
	}
	second, err := startWireGuard(ctx, cfg, device.run)
	if err != nil {
		t.Fatal(err)
	}
	if device.owner == "" || device.owner == firstOwner {
		t.Fatal("restart did not create a fresh firewall owner")
	}
	if err := second.Close(); err != nil || device.table != "" || device.present {
		t.Fatalf("recovered backend did not clean up its resources: %v", err)
	}
}

func TestWireGuardForwardingRefusesUnownedTableAndRevertsPartialStartup(t *testing.T) {
	ctx := context.Background()
	cfg := wgTestConfig(t)
	cfg.Egress = "egress0"
	device := &forwardingTestDevice{}
	if _, err := startWireGuard(ctx, cfg, device.run); err == nil || device.present {
		t.Fatal("started forwarding on an unconfigured egress")
	}
	device.hasForwarding = true
	device.brokenMTU = true
	if _, err := startWireGuard(ctx, cfg, device.run); err == nil || device.table != "" || device.present {
		t.Fatal("a partially installed forwarding profile survived startup failure")
	}
	device.brokenMTU = false
	device.table = (&WireGuardHandler{name: cfg.Interface}).firewallName()
	device.owner = "foreign"
	if _, err := startWireGuard(ctx, cfg, device.run); err == nil || device.owner != "foreign" || device.present {
		t.Fatal("startup adopted or deleted an unowned firewall table")
	}
}
