package agent

import (
	"context"
	"crypto/sha256"
	"encoding/json"
	"fmt"
	"net/netip"
	"strings"
)

const wireGuardForwardingMTU = 1400

func (h *WireGuardHandler) firewallName() string {
	hash := sha256.Sum256([]byte(h.name))
	return fmt.Sprintf("hk_wg_%x", hash[:8])
}

func (h *WireGuardHandler) startForwarding(ctx context.Context, egress string) error {
	forwarding, err := h.command(ctx, "sysctl", "-n", "net.ipv4.conf."+h.name+".forwarding")
	if err != nil {
		return err
	}
	if strings.TrimSpace(string(forwarding)) != "1" {
		return fmt.Errorf("configure IPv4 forwarding for new interfaces on the dedicated WireGuard node")
	}
	table := h.firewallName()
	if exists, _, err := h.firewallOwner(ctx, table, h.identity); err != nil {
		return err
	} else if exists {
		return fmt.Errorf("WireGuard nftables table %s already exists", table)
	}
	rules := wireGuardRules(table, h.identity, h.name, egress, h.subnet.Masked(), wireGuardForwardingMTU-40)
	if _, err := h.command(ctx, "nft", rules); err != nil {
		return err
	}
	_, err = h.command(ctx, "ip", "link", "set", "dev", h.name, "mtu", fmt.Sprint(wireGuardForwardingMTU))
	return err
}

func wireGuardRules(table, owner, tunnel, egress string, pool netip.Prefix, mss int) string {
	chain := "ip " + table + " forward"
	fromTunnel := fmt.Sprintf("iifname %q oifname %q ip saddr %s", tunnel, egress, pool)
	toTunnel := fmt.Sprintf("iifname %q oifname %q ip daddr %s", egress, tunnel, pool)
	clamp := fmt.Sprintf("tcp flags & syn == syn tcp option maxseg size > %d counter tcp option maxseg size set %d", mss, mss)
	return strings.Join([]string{
		"create table ip " + table,
		"add chain ip " + table + " owner_" + owner,
		"add chain " + chain + " { type filter hook forward priority filter; policy accept; }",
		"add rule " + chain + " " + fromTunnel + " ct state { new, established, related } " + clamp,
		"add rule " + chain + " " + toTunnel + " ct state { established, related } " + clamp,
		"add rule " + chain + " " + fromTunnel + " ct state { new, established, related } accept",
		"add rule " + chain + " " + toTunnel + " ct state { established, related } accept",
		fmt.Sprintf("add rule %s iifname %q counter drop", chain, tunnel),
		fmt.Sprintf("add rule %s oifname %q drop", chain, tunnel),
		"add chain ip " + table + " postrouting { type nat hook postrouting priority srcnat; policy accept; }",
		"add rule ip " + table + " postrouting " + fromTunnel + " masquerade",
	}, "; ")
}

func (h *WireGuardHandler) firewallOwner(ctx context.Context, table, identity string) (exists, owned bool, err error) {
	raw, err := h.command(ctx, "nft", "-j", "list", "tables")
	if err != nil {
		return false, false, err
	}
	type object struct {
		Family string `json:"family"`
		Name   string `json:"name"`
		Table  string `json:"table"`
	}
	var listing struct {
		Objects []struct {
			Table *object `json:"table"`
		} `json:"nftables"`
	}
	if err := json.Unmarshal(raw, &listing); err != nil {
		return false, false, err
	}
	for _, entry := range listing.Objects {
		if entry.Table != nil && entry.Table.Family == "ip" && entry.Table.Name == table {
			exists = true
			break
		}
	}
	if !exists {
		return false, false, nil
	}
	raw, err = h.command(ctx, "nft", "-j", "list", "table", "ip", table)
	if err != nil {
		return true, false, err
	}
	var contents struct {
		Objects []struct {
			Chain *object `json:"chain"`
		} `json:"nftables"`
	}
	if err := json.Unmarshal(raw, &contents); err != nil {
		return true, false, err
	}
	for _, entry := range contents.Objects {
		if entry.Chain != nil && entry.Chain.Family == "ip" && entry.Chain.Table == table &&
			identity != "" && entry.Chain.Name == "owner_"+identity {
			return true, true, nil
		}
	}
	return true, false, nil
}

func (h *WireGuardHandler) clearFirewall(ctx context.Context, identity string) error {
	table := h.firewallName()
	exists, owned, err := h.firewallOwner(ctx, table, identity)
	if err != nil || !exists {
		return err
	}
	if !owned {
		return fmt.Errorf("WireGuard nftables table %s ownership changed", table)
	}
	_, err = h.command(ctx, "nft", "delete", "table", "ip", table)
	return err
}
