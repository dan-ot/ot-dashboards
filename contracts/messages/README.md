# Ingestion messages

The shared Azure Storage Queue carries Base64-encoded UTF-8 JSON. Consumers
must decode Base64, validate the envelope, and allowlist both `messageType`
and `schemaVersion`. Reject or quarantine unknown types, versions and invalid
references; never treat an envelope as an instruction to fetch an arbitrary URL.
New optional fields may be ignored within version 1. Incompatible changes
require a new version.

The first contract is
[dmarc-mail-received-v1.schema.json](dmarc-mail-received-v1.schema.json).
It contains only the tenant, mailbox and Graph message identifiers; no
client state, attachments or email content. Consumers must independently
check tenant and mailbox against their configuration, then fetch the message
by its ID using the configured mailbox, not a notification URL.

`eventId` is the lowercase hexadecimal SHA-256 digest of the UTF-8 string
`tenantId + "\n" + mailboxId + "\n" + messageId`, without a trailing newline.
GUIDs are lowercase in `D` format. This identity is stable for redelivery of
the same message identifier, but Graph message IDs can change when a message
is moved. Processing must also deduplicate reports and tolerate retries.
Publishing a batch is not atomic: a failed request can have already queued
some items and Graph may redeliver the entire batch.
