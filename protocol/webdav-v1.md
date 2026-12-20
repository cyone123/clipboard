# WebDAV storage protocol v1（已弃用，各端待迁移）

> 本规范冻结，保留用于旧客户端兼容、维护和迁移。后续设计见 [WebDAV v2](webdav-v2.md)。当前客户端仍使用 v1，迁移前请保留原目录，禁止混写。

HTTPS with system trust, Basic application credentials, no redirects. Required methods: PROPFIND/MKCOL/GET/PUT/MOVE/DELETE. XML external entities forbidden. Hrefs must remain under configured root. No E2EE or remote GC.

Root defaults to clipboard/v1/. metadata/protocol.json = {protocolVersion:1,repositoryId:32hex}. streams/{writerId}/head.json = {protocolVersion:1,repositoryId,writerId,seq}. streams/{writerId}/batches/{(seq-1)/256}/{seq}.json = {protocolVersion:1,repositoryId,writerId,seq,records:[{event:Change,payloadAvailable:boolean}]}. seq starts1, max safe integer. Up to64 records/262144 UTF8 bytes. All event constraints from LAN v1 remain. Batch and origin sequences are independent; relay preserves original events. blobs/{first2hex}/{sha256} contains exact UTF8 or image original bytes.

Only the writer modifies its head. Frozen batch bytes are persisted before IO. Upload unique .tmp file, GET/hash verify, MOVE with Overwrite:F to immutable destination. Existing destination must match. Head uses verified temporary + MOVE Overwrite:T. Readers consume consecutive batches up to head; missing/corrupt batch cannot advance cursor. Cursor and events commit together. Availability false means body unavailable at publication, not a fabricated complete item; body may subsequently appear. Payload failures do not block later events/deletes. Local upload progress advances after head verification.

If MOVE Overwrite:T returns 409 for an existing head, Windows can use a conditional PUT. Read the entity tag with Depth:0 PROPFIND and verify the current head still matches the previously read bytes. Send If-Match with the provider's tag and verify the result by GET. An already identical head is success. A failed precondition leaves the frozen batch pending. This fallback never applies to immutable files.

Only streams/ is listed (Depth:1), max256 writers. Batch buckets and blobs use deterministic paths, never unbounded PROPFIND. Acknowledgements belong to repositoryId, not URL alone. Metadata mismatch/missing after join requires user action. Credentials grant access to all contents; origin IDs are deduplication, not end-to-end signatures.
