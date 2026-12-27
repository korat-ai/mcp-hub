# Korat Node Protocol — Cryptography

Two independent mechanisms: a retired node authentication scheme, kept for
reference, and the relay payload encryption.

## 1. Node authentication (RETIRED)

The cloud no longer accepts this. It authenticates a node by its bearer token
only (`SPEC.md` §1) and ignores `node_auth_token`.

```
node_auth_token = base64( HMAC-SHA256( key = utf8(owner_token), msg = utf8(node_id) ) )
```

- Both sides recompute independently from the shared `owner_token`; they match iff both
  know the same owner token. A stranger who does not know `owner_token` cannot forge a
  token for ANY `node_id` in the space.
- Verification is constant-time; empty/null tokens always fail.
- Reference: `Korat.Domain.Auth.NodeAuthTokens` (C#). Conformance vectors:
  `test-vectors/node-auth.json`.

Threat model: defends against internet-stranger node impersonation. A holder of the owner
token can claim any node id in their own space — acceptable under single-owner-per-space.

---

## 2. Relay E2E encryption (031)

`korat connect` starts this handshake and the publisher runtimes answer it. MCP clients
that connect through the Space-MCP endpoint do not use it: the cloud terminates them.

> **031-relay-confidentiality supersedes the earlier random-nonce sketch in this section.**
> The `RelayCrypto` class (random nonce, no AAD, symmetric key) was a placeholder; it is
> preserved for legacy compatibility but is NOT used in the E2E path. The normative
> implementation is `E2eHandshake` + `E2eSessionCipher`.

### 2.1 Overview

Per-session ECDH key exchange (P-256 ephemeral) followed by AES-256-GCM payload
encryption. The cloud relays the handshake messages and the encrypted frames but never
sees plaintext content or the derived session key.

A runtime announces `"e2e-v1"` in its `NodeHello.capabilities`. `korat connect` never
falls back to plaintext. A consumer that sends no offer gets a plaintext session, unless
the server is encrypted-only (§2.7, §2.8).

### 2.2 Key exchange

```
Agent                           Cloud (relay)                    Publisher
  │                                 │                                │
  │── E2eKeyOffer ─────────────────►│                                │
  │   {session_id, version=1,       │─── E2eKeyOffer ───────────────►│
  │    curve="p256",                │    (stamped with mcp_server_id)│
  │    pub_key=agentSpki,           │                                │
  │    salt=16-byte-random}         │                                │
  │                                 │◄── E2eKeyAnswer ───────────────│
  │◄── E2eKeyAnswer ────────────────│    {pub_key=publisherSpki,     │
  │    {pub_key=publisherSpki,      │     confirm_tag, server_name,  │
  │     confirm_tag, server_name,   │     identity_key,              │
  │     identity_key,               │     identity_signature}        │
  │     identity_signature}         │                                │
  │── E2eKeyConfirm ───────────────►│                                │
  │   {confirm_tag}                 │─── E2eKeyConfirm ─────────────►│
```

If the publisher node does not support `e2e-v1`, the cloud sends `E2eNotSupported` to
the agent instead of forwarding the offer.

### 2.3 Key derivation

```
transcript_hash = SHA256(
    utf8(session_id) || 0x00 ||
    utf8(agent_client_id) || 0x00 ||
    utf8(publisher_node_id) || 0x00 ||
    salt(16) ||
    agent_spki ||
    publisher_spki
)

ikm    = ECDH shared secret (P-256 raw X-coordinate, big-endian)
hkdf   = HKDF-SHA256(ikm, salt=offer.salt, info=utf8("korat-relay-e2e-v1") || transcript_hash)
okm    = 96 bytes: K_payload(32) | K_conf(32) | reserved(32)
```

- `K_payload` — 32-byte AES-256-GCM key for payload encryption.
- `K_conf` — 32-byte key for confirm HMAC tags.
- `reserved` — zeroed immediately; not returned to callers.

Reference: `Korat.Protocol.E2eHandshake` (C#).

### 2.4 Confirm tags

```
publisher_confirm = HMAC-SHA256(K_conf, utf8("publisher-confirm") || transcript_hash)
agent_confirm     = HMAC-SHA256(K_conf, utf8("agent-confirm")     || transcript_hash)
```

The confirm tags are sent in `E2eKeyAnswer` (publisher → agent) and `E2eKeyConfirm`
(agent → publisher) respectively. They prove both parties derived the same `K_conf`
from the same ECDH shared secret and transcript.

Verification is constant-time (`CryptographicOperations.FixedTimeEquals`).

### 2.5 Frame encryption (E2eSessionCipher)

```
nonce  = dir(1B) || 0x00 0x00 0x00(3B) || seq(8B big-endian)  → 12 bytes
AAD    = "korat-frame-v1"(14B) || sessionId_utf8 || 0x00 || dir(1B) || seq(8BE) || SHA256(meta_bytes)
wire   = tag(16B) || ciphertext                                 (nonce NOT transmitted)
```

- **dir**: `0x00` = agent→publisher (`client_to_server`); `0x01` = publisher→agent.
- **seq**: per-direction counter starting at 0. A receiver accepts exactly the next number, so a
  repeated, reordered or missing frame ends the session (`CryptographicException` in C#).
- **meta_bytes**: serialized `FrameMetadata` proto bytes. Empty → `SHA256(empty)`.
- **tag**: 16-byte GCM auth tag prepended to ciphertext.
- Decryption MUST reject frames with `wire.Length < 16`.
- `K_payload` is zeroed on `E2eSessionCipher.Dispose()`.

Reference: `Korat.Protocol.E2eSessionCipher` (C#).
Conformance vectors: `test-vectors/e2e-cipher.json` (includes tampered-tag, tampered-AAD,
wrong-direction, replayed-seq negative cases).

### 2.6 Cleartext metadata header (FrameMetadata)

Each E2E-encrypted frame carries a **cleartext** `FrameMetadata` proto message
(field 9 of `RelayFrame`) stamped by the sender:

| Field | Type | Description |
|---|---|---|
| `tool_name` | string | MCP tool name from `tools/call`; empty for responses/chunks |
| `kind` | string | `"request"` \| `"response"` \| `"notification"` \| `"chunk"` |
| `category` | string | `"tool_call"` \| `"tool_result"` \| `"lifecycle"` \| `"other"` |
| `payload_bytes` | uint64 | Byte count of the plaintext payload (ct.Length − 16) |

The cloud reads ONLY this header for inspection/policy (see `McpToolCallInspector.ObserveMetadata`).
It is **AAD-bound**: `SHA256(meta_bytes)` is included in the frame's AAD, so a cloud
that alters any metadata field causes AEAD failure at the peer.

Reference: `Korat.Protocol.FrameMetadataFactory` (C#).

### 2.7 Trust model

#### Passive cloud (DB dump / log scrape / full-transcript sniff)

The cloud observes: `session_id`, `agent_client_id`, `publisher_node_id`, `offer.pub_key`,
`answer.pub_key`, `offer.salt`, confirm tags, all frame ciphertexts + metadata headers.

With only public keys and the transcript, a passive observer **cannot** compute the ECDH
shared secret. Therefore it cannot derive `K_payload` or decrypt/forge any frame.
This is the primary threat this design defeats.

#### Active cloud (key swap)

An active cloud can substitute `pub_key` in both the offer and the answer. The confirm tags do
not reveal this, because such a cloud completes one consistent handshake with each side.

The publisher's long-lived identity key does. The publisher signs every answer:

```
signature = ECDSA-P256-SHA256(identity_key,
    utf8("korat-publisher-identity-v1") || 0x00 || transcript_hash(32) || utf8(server_name))
fingerprint = "SHA256:" || base64_without_padding(SHA256(identity_key_spki))
```

- `identity_signature` is `r || s`, 64 bytes. `identity_key` is SPKI DER.
- The transcript hash covers both ephemeral keys, so a signature cannot be moved to another
  exchange.
- `server_name` is the name under which the publisher will start the server. The cloud chooses
  the server ID in the offer and could otherwise send the session to another server of the same
  publisher. The publisher settles the server when it accepts the offer and ignores the server ID
  in later frames.

The consumer verifies the signature, compares `server_name` with the server it asked for, and
compares the key with the one it remembers. It stops when any of them differs. It remembers the
key on first use, or takes the fingerprint from the person who set it up. Only a first contact
without a fingerprint relies on the cloud being honest at that moment.

The .NET runtime keeps its key in `~/.korat/publisher-key.pem` and prints the fingerprint when it
starts. The Rust publisher derives its key from the local approval secret.

Reference: `Korat.Protocol.E2ePublisherIdentity` (C#).
Conformance vectors: `test-vectors/e2e-handshake.json`, for the key exchange and the signature.

#### What the cloud can still do

- It decides who may open a session. A hostile cloud can open one of its own and call a server
  without any consumer. End-to-end encryption protects what a consumer and a publisher say to each
  other, not the publisher from its cloud.
- It sees who talks to which server, when and how much, and the tool name (§2.6).
- It can delay messages or stop delivering them. It cannot change, repeat, reorder or leave out a
  message unnoticed: the next one ends the session. Messages held back at the end look like a
  slow server.

#### Downgrade

A publisher that accepted an offer never carries plaintext in that session: a missing or wrong
confirm tag closes it. An encrypted-only server (`korat mcp add --encrypted-only`) refuses every
session without a handshake, whatever the cloud asks for. The publisher reports the setting in
`ServerDesc.encrypted_only`, so that the cloud offers the server only to consumers that can use it.

The cloud marks a session as encrypted when the publisher's answer carries a signature. The mark is
for the owner's session list. It proves nothing about a hostile cloud: only `korat connect` can
check the signature.

### 2.8 Backward compatibility

- A publisher without the `"e2e-v1"` capability, or a cloud that does not know `E2eKeyOffer`:
  `korat connect` gets no valid answer, says so and sends nothing. It never falls back to plaintext.
- A consumer that sends no offer, such as a Space-MCP session: the session is plaintext
  (`RelayFrame.enc=0`, no `meta` field), and the cloud's inspector parses the payload.
- Legacy `RelayFrame` fields 1–7 are byte-identical; `enc` and `meta` are absent when
  their values are zero/null (proto3 default = no bytes on wire).

---

## 3. Removed: legacy random-nonce cipher

An earlier `RelayCrypto` placeholder (AES-256-GCM, random nonce per frame,
wire `nonce(12) || tag(16) || ciphertext`) was never wired into the live
gateway and has been removed along with its `test-vectors/relay-crypto.json`
conformance fixture. §2 is the only relay payload cipher.
