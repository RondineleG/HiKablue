package agent

import (
	"context"
	"encoding/binary"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"io"
	"net"
	"time"
)

// ControlClient speaks the engine's length-prefixed JSON control protocol.
// It intentionally has no persistent connection: every control operation is
// a small request/response and a fresh Unix connection keeps cancellation
// and ownership simple.
type ControlClient struct {
	SocketPath string
	Timeout    time.Duration
}

type stagePayload struct {
	lab             uint32
	ip              string
	epoch           uint64
	sender, peer    uint32
	egress, ingress []byte
}

// Keep key bytes out of immutable strings and encoding/json's pooled buffers.
// Allocate the entire tail before appending either key so no copy survives growth.
func (p stagePayload) frame(id string) ([]byte, error) {
	if len(p.egress) != 32 || len(p.ingress) != 32 {
		return nil, fmt.Errorf("expected two 32-byte keys")
	}
	prefix := fmt.Appendf(nil, `{"request_id":%q,"version":1,"op":"StagePeer","payload":{"lab_session_id":%d,"virtual_ip":%q,"key_epoch":%d,"sender_index":%d,"peer_index":%d,"egress_key":"`, id, p.lab, p.ip, p.epoch, p.sender, p.peer)
	const between = `","ingress_key":"`
	const end = `"}}`
	buf := make([]byte, len(prefix), len(prefix)+128+len(between)+len(end))
	copy(buf, prefix)
	clear(prefix)
	buf = hex.AppendEncode(buf, p.egress)
	buf = append(buf, between...)
	buf = hex.AppendEncode(buf, p.ingress)
	return append(buf, end...), nil
}

func controlFrame(id, op string, payload any) ([]byte, error) {
	if op == "StagePeer" {
		stage, ok := payload.(stagePayload)
		if !ok {
			return nil, fmt.Errorf("StagePeer requires validated key material")
		}
		return stage.frame(id)
	}
	return json.Marshal(struct {
		RequestID string `json:"request_id"`
		Version   int    `json:"version"`
		Op        string `json:"op"`
		Payload   any    `json:"payload"`
	}{id, 1, op, payload})
}

type controlResponse struct {
	RequestID string          `json:"request_id"`
	Status    string          `json:"status"`
	Result    json.RawMessage `json:"result"`
	Error     *struct {
		Code    string `json:"code"`
		Message string `json:"message"`
	} `json:"error"`
}

// Call sends one op and decodes its result into out when out is non-nil.
func (c ControlClient) Call(ctx context.Context, op string, payload any, out any) error {
	if c.SocketPath == "" {
		return fmt.Errorf("control socket path is empty")
	}
	timeout := c.Timeout
	if timeout <= 0 {
		timeout = 2 * time.Second
	}
	ctx, cancel := context.WithTimeout(ctx, timeout)
	defer cancel()

	var d net.Dialer
	conn, err := d.DialContext(ctx, "unix", c.SocketPath)
	if err != nil {
		return fmt.Errorf("dial control socket %s: %w", c.SocketPath, err)
	}
	defer conn.Close()
	if deadline, ok := ctx.Deadline(); ok {
		_ = conn.SetDeadline(deadline)
	}
	done := make(chan struct{})
	defer close(done)
	go func() {
		select {
		case <-ctx.Done():
			_ = conn.SetDeadline(time.Now())
		case <-done:
		}
	}()

	reqID := fmt.Sprintf("agent-control-%d", time.Now().UnixNano())
	req, err := controlFrame(reqID, op, payload)
	if err != nil {
		return err
	}
	defer clear(req)
	if err := binary.Write(conn, binary.BigEndian, uint32(len(req))); err != nil {
		return fmt.Errorf("write control frame length: %w", err)
	}
	if _, err := conn.Write(req); err != nil {
		return fmt.Errorf("write control frame: %w", err)
	}

	var n uint32
	if err := binary.Read(conn, binary.BigEndian, &n); err != nil {
		return fmt.Errorf("read control frame length: %w", err)
	}
	if n > 1<<20 {
		return fmt.Errorf("control frame of %d bytes exceeds 1 MiB", n)
	}
	frame := make([]byte, n)
	defer clear(frame)
	if _, err := io.ReadFull(conn, frame); err != nil {
		return fmt.Errorf("read control frame: %w", err)
	}
	var resp controlResponse
	if err := json.Unmarshal(frame, &resp); err != nil {
		return fmt.Errorf("decode control response: %w", err)
	}
	if resp.RequestID != reqID {
		return fmt.Errorf("control response request_id %q does not match %q", resp.RequestID, reqID)
	}
	if resp.Status != "ok" {
		if resp.Error != nil {
			return fmt.Errorf("%s: %s", resp.Error.Code, resp.Error.Message)
		}
		return fmt.Errorf("control op %s failed without an error code", op)
	}
	if out != nil {
		if err := json.Unmarshal(resp.Result, out); err != nil {
			return fmt.Errorf("decode control result for %s: %w", op, err)
		}
	}
	return nil
}

type ControlEpoch struct {
	KeyEpoch    uint64 `json:"key_epoch"`
	SenderIndex uint32 `json:"sender_index"`
	PeerIndex   uint32 `json:"peer_index"`
	Role        string `json:"role"`
}

type ControlPeer struct {
	LabSessionID uint32         `json:"lab_session_id"`
	VirtualIP    string         `json:"virtual_ip"`
	Endpoint     string         `json:"endpoint"`
	Epochs       []ControlEpoch `json:"epochs"`
}

type ControlSessions struct {
	BackendInstanceID string        `json:"backend_instance_id"`
	Peers             []ControlPeer `json:"peers"`
}

func (c ControlClient) Sessions(ctx context.Context) (ControlSessions, error) {
	var sessions ControlSessions
	err := c.Call(ctx, "GetSessions", map[string]any{}, &sessions)
	return sessions, err
}
