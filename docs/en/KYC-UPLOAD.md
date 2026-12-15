# Resumable KYC document upload

Portuguese original: [../UPLOAD-KYC.md](../UPLOAD-KYC.md)

This page shows you how to send a KYC document (the front or back of an ID, a proof of address, or a selfie) straight to object storage in parts, pick the upload back up after a dropped connection without resending what already arrived, and follow the document until it is verified or rejected. It also explains why the bytes never pass through the service, how every step survives being repeated, and what is not proven yet.

The design follows the resumable uploads of Google Drive and YouTube: the client first asks for an upload session, the server records the metadata and tells the client where to send the bytes, and the session can always answer how much has arrived. The difference is that the destination here is an S3 multipart upload, so "how much has arrived" is the list of parts the bucket already holds.

## The flow

The client opens a session with `POST /kyc-documents`, sending an `Idempotency-Key` and the exact size of the file:

```json
{ "holderId": "…", "kind": "proof-of-address", "fileName": "proof.pdf", "contentType": "application/pdf", "sizeBytes": 11534459 }
```

You get back a 201 with `Location: /kyc-documents/{documentId}`. The body tells you how the file was cut (`partSize`, `partCount`) and gives you, for each part, a pre-signed `PUT` URL along with the exact size that part must have. That size is signed into the URL as the `Content-Length`, so the bucket refuses a larger or smaller body instead of keeping it until the window closes. Every part is `partSize` bytes except the last, which takes the remainder. Send each part straight to the bucket, in any order, in parallel if you like.

If the connection drops halfway, ask `GET /kyc-documents/{documentId}/upload`. The service lists the parts the bucket already holds (`uploadedParts`, with number, size and ETag) and returns a fresh URL only for the ones still missing (`pendingParts`). A part that arrived with a size other than planned counts as missing, and sending the same part number again replaces it. So resuming is always the same question, wherever the upload stopped.

Once nothing is missing, call `POST /kyc-documents/{documentId}/complete`. The service checks the bucket again for every part at the right size, joins the parts into the final object, checks the object's size and moves the document to `pending`. The answer is a 202, because verification still has to happen. If a part is missing, you get a 409 `kyc.upload_incomplete` that names the missing part numbers.

From then on, `GET /kyc-documents/{documentId}` returns the status. Only a `verified` document carries a `downloadUrl`, a pre-signed `GET` URL that lives for 60 seconds by default; to download again later, just ask again.

## Statuses

| Status | Meaning |
|---|---|
| `uploading` | The session is open and the bucket holds a multipart upload for it |
| `pending` | The parts were joined and the document waits for the scan worker. It is also where a document goes back after a failed scan |
| `scanning` | A worker took the document and holds a lease on it |
| `verified` | The scan passed. Only here is there a download URL |
| `rejected` | The scan refused the file and its object was deleted from the bucket. `rejection.code` says why: `kyc.content_mismatch`, `kyc.malware_detected`, `kyc.size_mismatch` or `kyc.scan_gave_up` |
| `expired` | The upload window closed before `complete`. The multipart upload was aborted in the bucket |

The allowed moves live in `KycDocumentStateMachine`: `uploading` goes to `pending` or `expired`, `pending` goes to `scanning`, and `scanning` goes to `verified`, `rejected` or back to `pending`. The three final statuses never move again.

## Why the bytes skip the service

A 20 MiB document going through the API would tie up a connection and service memory for the whole upload, and a client on a poor network would hold that cost for minutes. With pre-signed URLs, the service only signs and the bucket receives the bytes. The bucket credentials stay in the service: the URL carries only a signature, valid for that key, that upload, that part number, that size and a short time (15 minutes by default, and never past the end of the upload window). The multipart upload id never leaves the service either, because the client has no use for it.

## How every step survives a repeat

Opening a session is idempotent on the `Idempotency-Key`. The same key with the same file returns the same document and opens no second multipart upload, while the same key with a different file (another kind, size, name or content type) is a 409 `kyc.idempotency_key_reused`.

The service writes the row first, object key included, and opens the multipart upload in the bucket second. That way the quota and the `Idempotency-Key` are settled before the bucket is touched, and a refused start leaves nothing behind. If the service dies between the two steps, an `uploading` row is left without a multipart upload. The retry with the same key, or the resume, opens the upload at that point and records it with an `UPDATE … WHERE upload_id = ''`; if two requests race, the loser aborts its own upload and takes the winner's. And if the service dies after opening the upload but before recording it, that upload still sits under a key that belongs to a row, so the worker aborts it when the row expires.

Completing twice does no harm. A document that has already left `uploading` comes back as it is. And if the bucket already joined the parts but the service died before writing the row, the second call no longer finds the multipart upload, sees that the object exists with the declared size and moves the document to `pending` anyway.

Every status change in Postgres is a single `UPDATE` whose `WHERE` names the status it leaves, which means a repeated or late change finds no row to touch. For the scan, the `WHERE` also names the attempt number the worker holds. So a worker that stalled past its lease and lost the document to another one cannot overwrite the decision of the worker that took over.

## The scan

A worker runs on every Accounts replica and does two jobs on every pass. First, it closes uploads whose window ran out (24 hours by default): it lists every multipart upload open in the bucket for that row's key, including one that was never recorded on the row, aborts each of them and moves the row to `expired`. The worker owns this cleanup, rather than a bucket lifecycle rule, because MinIO refuses an `AbortIncompleteMultipartUpload` rule: when we tried to set one, MinIO from the same image the Compose stack uses answered "The XML you provided was not well-formed". The listing always asks for the exact key because, on that same MinIO, listing multipart uploads by a prefix that is not a whole key came back empty while uploads were still open. If the object already exists at the right size, because a `complete` died halfway, the document goes to `pending` instead of expiring. Then it takes one `pending` document with an `UPDATE … WHERE id = (SELECT … FOR UPDATE SKIP LOCKED)`, marks it `scanning`, renews the lease and counts the attempt.

The scan itself is fake, and its name says so: `FakeKycDocumentScanner`. It reads the first 64 KiB of the object and rejects a file whose leading bytes do not match the declared type (`%PDF-` for PDF, the 8-byte PNG signature, `FF D8 FF` for JPEG) and a file that carries the EICAR test signature, which every real antivirus flags. Before that, the worker checks that the object has the declared size. When the decision is a rejection, the worker deletes the object right after recording it, because a rejected document gives its quota slot back and its bytes should not keep taking up room. If that delete fails, the failure is logged and the row stays `rejected`, since the decision is already final.

A failure to read the bucket sends the document back to `pending`, with a wait that grows on every attempt. When the attempts run out (5 by default), the document is rejected with `kyc.scan_gave_up`. The scan fails closed, so a document that could never be read never becomes `verified`.

## Limits and quota

| Limit | Default | Error |
|---|---|---|
| Maximum document size | 20 MiB | 400 `kyc.too_large` |
| Minimum size | 1 byte | 400 `kyc.empty` |
| Content types | `application/pdf`, `image/jpeg`, `image/png` | 400 `kyc.unsupported_content_type` |
| Document kinds | `identity-front`, `identity-back`, `proof-of-address`, `selfie` | 400 `kyc.unsupported_kind` |
| File name | 1 to 120 characters, no control characters or slashes | 400 `kyc.invalid_file_name` |
| Documents per customer | 10 | 422 `kyc.quota_exceeded` |
| Bytes per customer | 100 MiB | 422 `kyc.quota_exceeded` |

The quota is per tenant and customer, and it counts the documents that still take up room: `uploading`, `pending`, `scanning` and `verified`. A rejected or expired document frees its slot. In Postgres, the quota check and the insert run in one transaction that first takes an advisory lock on the customer (`pg_advisory_xact_lock(hashtextextended('kyc:{tenant}:{customer}', 0))`). That serialises concurrent starts by the same customer and nobody else, and it is what stops two parallel requests from slipping under the quota together.

The part size is 5 MiB, the smallest part S3 accepts unless it is the last one. The configuration refuses a smaller value at startup, and it also refuses a `Kyc:MaxBytes` that would need more than 10,000 parts, the most S3 accepts in one multipart upload.

## Who sees what

A customer can open a session only for themselves, so a token of another customer gets a 403 `kyc.forbidden`. Reading, resuming or completing a document of another customer or another tenant answers 404 `kyc.not_found`, exactly like an id that does not exist, so someone else's id confirms nothing. An operator or admin of the same tenant can read the document and download it once verified, but cannot resume or complete a customer's upload.

The file name in the download's `Content-Disposition` goes through `KycDocuments.SafeFileName`, which keeps only ASCII letters and digits, dots, dashes and underscores. The original name stays on the row.

## Configuration

KYC shares the object store of statement exports (`ObjectStore:Endpoint`, `ObjectStore:PublicEndpoint`, `ObjectStore:AccessKey`, `ObjectStore:SecretKey`, `ObjectStore:Region`) but writes to a bucket of its own, `ObjectStore:KycBucket` (default `lab-kyc-documents`). The bucket is separate because its lifecycle is different: an export file expires after days, while a KYC document stays, and only abandoned multipart uploads are removed, by the worker. The bucket is created on the first upload, because a replica that runs no worker also opens sessions, and again when the worker starts.

`Kyc:ConnectionString` keeps the rows in Postgres; without it they live in memory and vanish on restart. Without an object store, the endpoints answer 503 `kyc.unavailable`. Everything else is tunable: `Kyc:MaxBytes`, `Kyc:PartSizeBytes`, `Kyc:MaxDocumentsPerCustomer`, `Kyc:MaxBytesPerCustomer`, `Kyc:PartUrlTtlSeconds`, `Kyc:DownloadUrlTtlSeconds`, `Kyc:UploadWindowSeconds`, `Kyc:ScanLeaseSeconds`, `Kyc:MaxScanAttempts`, `Kyc:PollMilliseconds` and `Kyc:Worker:Enabled`.

None of this is wired into Compose or the public demo yet: the code exists, and the tests start their own MinIO and Postgres.

## How it was proven

The unit tests in `tests/Unit/Lab.Accounts.Tests/KycDocumentTests.cs` run the service and the worker against an in-memory fake store. They cover how a file is cut into parts, a part of the wrong size counting as missing, the table of allowed and forbidden moves, every limit, a repeated start, a resume that signs only what is missing, a part URL that never outlives the window, an incomplete and a repeated `complete`, a `complete` the bucket finished before a crash, the quota by documents and by bytes, a refused start that never touches the bucket, a passing scan and both rejections, with the rejected object deleted from the bucket and the verified one kept, a rejection that stays final when the delete fails, a failure that ends in `kyc.scan_gave_up`, a late worker that cannot overwrite the decision, an abandoned upload that expires and frees its quota, a row left without an upload by a crash that gets one on the retry, and an expiry that also aborts an upload never recorded on the row.

The integration tests use Testcontainers to start a MinIO (the same image as Compose) and a Postgres 16 on ports Docker picks, with random credentials on every run. `KycUploadTests.cs` runs the API on a test host and sends real parts through the pre-signed URLs: an 11 MiB file in 3 parts with the middle one missing, the resume, the `complete`, the scan and a download checked by SHA-256; a repeated start that leaves a single multipart upload in the bucket; 404 for another customer, for the same customer in another tenant and for staff of another tenant, with reads allowed for staff of the same tenant; both rejections, with each rejected object deleted from the bucket; a part URL that MinIO refuses when the body is one byte larger or smaller; limits and quota, with no multipart upload in the bucket for the refused start; a download URL that expires and a fresh one that works; an abandoned upload that expires, with the multipart upload aborted and the part URL refused, since it expired along with the window; a start that died after opening its upload and before recording it, whose upload is aborted when the row expires; and a document claimed by a worker that died, verified by the next host after the lease.

`KycOptionsTests.cs` checks that the configuration refuses, at startup, a part smaller than 5 MiB and a maximum size that would need more than 10,000 parts.

`KycDocumentStoreTests.cs` runs one contract against both the in-memory store and the Postgres store: 20 concurrent starts against a quota of 3 create exactly 3, 10 concurrent starts with the same key write a single row, 20 concurrent workers take each pending document exactly once, a decision needs the attempt that holds the lease, a final status never moves, and of 10 concurrent attempts to record an upload on a row without one, exactly one wins.

## What is not proven yet

- The scan is fake. It detects no real malware and does not check that the file really is an ID; it only proves the state machine, the lease and the fail-closed behaviour around it. Because it reads only the first 64 KiB, an EICAR signature placed after that passes and the document becomes `verified`.
- A rejected object whose delete failed stays in the bucket. The failure is logged, but no sweep comes back later to remove it.
- The trigger is polling. A bucket notification (a MinIO or S3 object-created event) is not wired in, so the delay before a scan depends on the worker interval.
- There is no content checksum. The service checks part numbers and sizes and the object's size, but not a SHA-256 the client declares, so a part corrupted in transit at the right size would pass.
- A multipart upload opened under a key that no row knows is cleaned up by nobody. By design that cannot happen, because the row is written first, but there is no bucket sweep to prove it, since MinIO does not list multipart uploads by a partial prefix.
- Two replicas expiring the same row at once abort the same upload twice. The second abort is ignored, but that is only visible in the code, not in a test.
- Two API replicas competing for the same queue at the same moment are only proven at the store level, with concurrent workers inside one process.
- There is no server-side encryption with a per-tenant key, and no retention or deletion of a document on the holder's request.
- None of this is wired into Compose, the public demo or Kubernetes, and there was no volume test and no upload near the S3 limit of 10,000 parts.
