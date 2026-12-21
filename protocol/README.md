# Clip LAN Protocol v1

WebDAV 是独立存储适配器。[WebDAV v2](webdav-v2.md) 为新设计草案。[WebDAV v1](webdav-v1.md) 已弃用，旧库保留。iOS 和 Rust 原型支持 v2，两个版本使用独立的批次 Schema。复用此处事件身份、哈希、生命周期和收藏规则，不使用LAN配对或实时消息。共享ISyncStore/IDavStore/SyncCoordinator暂保留在既有.NET程序集内，避免无必要的程序集/表重命名；Android共享入口在sync包。

Transport: HTTPS TLS 1.2+, default TCP 47381. Discovery type `_clip-sync._tcp`; TXT `v=1`, `id=<deviceId>`. Discovery is untrusted. No public Internet forwarding.

## Encoding

UTF-8 JSON, camelCase, maximum depth 16. IDs are 32 lowercase hexadecimal characters; SHA-256 hashes are 64 lowercase hex. Integers are exact JSON integers in 0..9007199254740991, never floating-point counters. Unknown version/operation/fields fail closed. Clipboard text is exact strict UTF-8, at most 1048576 bytes. Binary payloads are SHA-256 addressed; image default limit 25 MiB, hard wire ceiling 100 MiB/40M pixels. Thumbnail and source-app metadata never travel.

`change.v1.json` defines events; semantic validation additionally requires upsert payload hash = content hash and per-type size/MIME/dimension constraints. Non-upsert events have no payload reference. Upsert introduces exactly one lifecycle; touch/favorite/delete reference observed lifecycle IDs, max256 per event. Larger deletions split into events atomically with the local mutation.

## Cryptography and pairing

P-256 SubjectPublicKeyInfo DER keys, Base64 RFC4648 padding, SHA256withECDSA DER signatures. Certificates bind server TLS to the same identity key. Candidate TLS trust is isolated to one explicit pairing exchange and pinned on its first handshake; it never authorizes history. Normal clients require the stored pin.

All cryptographic transcripts use exact UTF-8 fields joined by LF, no final LF, no embedded CR/LF. `Fields` is independent of JSON serialization. Pair context = Base64(Fields("clip-pair-v1", sessionId, serverId, serverSPKI, clientId, clientSPKI)). Both generate32 random bytes represented lowercase hex. Commitment=SHA256(Fields("clip-commit-v1",context,nonce)). Each must receive commitment before revealing; verify reveal before showing code. SAS=first4 bytes of SHA256(Fields("clip-sas-v1",context,serverNonce,clientNonce)), unsigned big endian mod1000000, zero-padded6 decimal digits. Both explicit confirmations required;120s monotonic deadline, max5 failures per pairing window, no automatic trust. Private key proof binds exchange data; untrusted caller cannot confirm on behalf of server UI.

Authenticated request proof=Fields("clip-request-v1",targetDeviceId,action,serverChallengeNonce,SHA256(exactUTF8Body)). Server-issued one-use random challenges expire120s. Each request verifies the saved peer public key, consumes challenge, and checks revocation. Requests cannot be replayed after restart because outstanding challenges are memory-only. No application bearer credentials in URLs/logs. HTTPS POST paths `/v1/<action>`; redirects forbidden, response cache disabled. Pagination and chunk bodies are bounded. Long polls <=25s.

## Merge semantics

Origins own seq starting1; relay preserves opId/origin/seq. Same op/seq different bytes is a protocol conflict, never overwrite. Receive cursor advances only across durably stored contiguous events. Payload readiness is independent from receipt, so missing images cannot hide later deletes. No regenerated events on remote merge.

Lifecycles are observed-remove set elements per contentId. Tombstone dominates all later replays/touches of that element. Concurrent unobserved add survives; local copy after visible deletion creates a new element. Favorites are LWW registers ordered(logicalCounter,originDeviceId), aggregated over surviving elements by the same order. Physical time only sorts presentation. Local capacity eviction is not delete; stale replay does not restore evicted payloads.

Queues, cursor, settings and capture source app remain local. Real-time notifications are separate volatile messages,15s lifetime, no offline replay, dedupe and deterministic logical order; writing them cannot create a local capture event or queue entry. Relays are trusted aggregators, not end-to-end origin authenticators.

## Implementation references / licenses

.NET Kestrel / ASP.NET Core: MIT, shared framework net8 pinned by repository SDK8.0.427. Microsoft.Data.Sqlite8.0.33, ProtectedData8.0.0: MIT. Android OkHttp4.12.0 / Okio3.6.0: Apache-2.0. NuGet/Gradle lockfiles and Gradle SHA256 verification are committed.

- https://learn.microsoft.com/aspnet/core/fundamentals/servers/kestrel/endpoints?view=aspnetcore-8.0
- https://square.github.io/okhttp/
- https://learn.microsoft.com/windows/win32/api/windns/nf-windns-dnsservicebrowse

## API and capabilities (frozen v1)

Hello: `protocolVersion,deviceId,name,publicKey,listenPort` (0 means client-only; Windows advertises its configured port). At most16 direct peers and256 origin cursors. Windows↔Windows records the reverse endpoint from the observed LAN address and declared port; the lexicographically smaller ID initiates, while Android always initiates. Address changes are accepted only after TLS pin and exact deviceId verification.

| Action | Request body | Response |
| --- | --- | --- |
| hello | `{}` | PeerHello; no history |
| pair-start | PeerHello | sessionId/server |
| pair-commit / pair-reveal | SignedRequest containing sessionId/value | commitment / nonce |
| pair-confirm / pair-status | SignedRequest containing sessionId/value | complete; server confirmation only through local UI |
| challenge | JSON deviceId string | random one-use nonce for a currently trusted peer |
| exchange | SignedRequest containing cursors/changes/wait | cursors/changes/missing assets |
| payload | SignedRequest containing hash/offset/count | Base64 data or null |
| upload-offset / upload | SignedRequest containing hash/offset/total/data | offset/complete/error; content rejection is separate from authentication failure |
| payload-ack | SignedRequest containing JSON hash string | `{}` |
| realtime | SignedRequest containing baseline/seen/outbound | latest/message |

SignedRequest fields: deviceId,nonce,body(exact JSON string),signature. Metadata pages max64 events/256KiB, top-level HTTP bodies max4MiB, depth16, no duplicate keys. Response missing-assets max64. Text is also a separate hash-addressed payload, not event JSON. Receipt cursor does not acknowledge payload availability. Original bytes remain pinned for known offline peers until explicit payload ACK; revocation releases that peer's pin.

HTTP GET `/v1/blob/{sha256}` supports `Range: bytes=start-end` with256KiB max and `X-Clip-Proof: Base64(UTF8(SignedRequest))`, signed as action `payload` with the exact hash/offset/count body. Range must match the proof. Response206 with Content-Range and binary bytes,404 if unavailable. No arbitrary paths or URLs.

RealtimeMessage: messageId,originDeviceId,logicalCounter,asset(upsert metadata),remainingMs. It is never a durable change. Each hop reserves3s from its remaining lifetime; realtime HTTP calls time out after3s. Baseline calls return latest ID but no message. Latest-value selection is(logicalCounter,originDeviceId), dedupe max512 IDs for15s. Images use the ordinary validated payload path and are written only while still current, opted in and unpaused. History reception cannot enqueue or re-broadcast a capture.

No event/tombstone metadata GC in P4. Rejected payloads can be retried explicitly; application limits can be lower than wire limits (Android16M pixels). A local eviction marker suppresses stale automatic downloads; a new remote favorite may restore it to honor favorite retention. Relays preserve original IDs but are trusted data aggregators, not origin signature authorities.
