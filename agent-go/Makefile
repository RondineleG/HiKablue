# agent-go build helpers. See .go-version and ../proto/README.md for the
# Go toolchain and the independent protobuf generator versions.

PROTO_DIR   := ../proto
GEN_DIR     := gen/edge/v1
PROTOC      ?= protoc
PROTOC_GEN_GO     ?= protoc-gen-go
PROTOC_GEN_GO_GRPC ?= protoc-gen-go-grpc

.PHONY: proto test vet build

proto:
	PATH="$(HOME)/go/bin:$$PATH" $(PROTOC) \
		--go_out=$(GEN_DIR) --go_opt=paths=source_relative \
		--go-grpc_out=$(GEN_DIR) --go-grpc_opt=paths=source_relative \
		-I $(PROTO_DIR) $(PROTO_DIR)/edge_orchestrator.proto

test:
	go test ./...

vet:
	go vet ./...

build:
	go build ./...
