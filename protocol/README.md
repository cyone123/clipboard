# Clip LAN Protocol v1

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
