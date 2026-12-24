# Implementation plan

## Scope and assumptions

Build a single-domain DMARC aggregate reporting pipeline for a shared Microsoft
365 mailbox. Expect one or two reports per day, use South Central US, retain
parsed data for six months and target less than $10 per month in Azure costs.
The target is not a guarantee; validate actual pricing and availability before
deployment. Additional domains are expected to use separate deployments.

The repository should also leave room for unrelated future sources, such as
Azure Monitor or Application Insights log counts. Those sources are out of
scope for the initial implementation.

## Repository structure

Keep ingest and processor source code under `src/ingest/` and `src/process/`,
starting with `dmarc-mail` and `dmarc` respectively. The F# Functions project
in `src/` builds and deploys these functions as one app. Add `src/routing/` and
`src/data/` when implementing the router or read-only data interface. Place
language-neutral message schemas under `contracts/messages/`, shared .NET code
under `src/shared/dotnet/` only when needed, infrastructure under `infra/`,
and tests and sanitized fixtures under `tests/`. The proposed layout is shown
in [README.md](README.md).

The shared Functions app owns its runtime and dependencies; its functions
share deployment, configuration and a security boundary. Keep the read-only
reporting interface separately secured. Additional independently deployed apps
may use different runtimes where justified. Use one GitHub Actions workflow
to build and validate the apps, run the tests that are present, and deploy
after the required approval.

## Proposed architecture

```text
Shared Microsoft 365 mailbox
  -> Microsoft Graph message change notification
  -> HTTPS Azure Function webhook
  -> Azure Storage Queue
  -> Azure Function processing worker
  -> Azure Table Storage
  -> Entra-protected read-only data interface
  -> Power BI Desktop or Excel
```

Use a scale-to-zero Azure Functions plan, with timer-driven functions for
subscription management, reconciliation and retention. Keep the ingestion and
reporting concerns separate so the data interface can later support an
authenticated website without changing report ingestion.

### Shared queue and future routing

Ingest functions publish a language-neutral, versioned message envelope with at
least a message type, schema version, event ID and source reference. The
contract must define validation and compatibility rules. Keep attachments and
secrets out of queue messages; validate references before accessing data.

Initially the DMARC processor can consume the shared ingestion queue directly.
When independent processors are added, replace that direct consumer with a
router that consumes the shared queue and forwards each supported message type
to the appropriate processor queue. Azure Storage Queue consumers compete for
messages and cannot selectively consume by message type from the same queue.
This keeps a shared ingestion queue without requiring a queue for each ingest
source, while giving independently deployed processors their own destinations.
Coordinate the transition so the original processor and router do not compete
for shared-queue messages.

Use an explicit routing allowlist, reject or quarantine unknown message types
and versions, and monitor failures. The router must durably enqueue the
destination message before acknowledging the source message. Redelivery can
still duplicate messages, so routing and processing must tolerate retries and
use stable identities for idempotency.

### 1. Mailbox access and notifications

- Use the shared mailbox's object ID and a Graph subscription to message
  creation in the monitored folder. The mailbox itself does not directly
  configure a webhook; the application creates and renews the Graph
  subscription.
- Use application `Mail.Read` access with Exchange Online Application RBAC
  scoped to the shared mailbox. A separately granted, unscoped Entra permission
  can override the intended restriction; audit all grants and test both an
  in-scope and an out-of-scope mailbox.
- Prefer managed identity where supported, and avoid long-lived application
  secrets. Verify the selected identity and scoped permission configuration
  work for subscription management and message and attachment retrieval.
- Automatically renew subscriptions before expiration, handle lifecycle
  notifications and alert if renewal or reauthorization fails.
- Periodically reconcile the monitored folder using Graph delta queries so
  missed notifications can be recovered. Persist delta state only after the
  corresponding work has been durably queued; define a recovery procedure for
  expired or invalid delta state. Mailbox retention must be long enough to
  cover the recovery window.

### 2. Webhook and work queue

- Expose a public HTTPS endpoint compatible with Graph's endpoint validation.
  Apply the documented Graph notification source IP restrictions where
  practical, maintain them as Microsoft changes its ranges, and test that both
  notification and validation traffic still work.
- Use a high-entropy secret `clientState`, keep it out of logs, and validate it
  for each notification along with the known subscription ID, tenant and
  expected resource. Do not rely on source IP filtering alone.
- Handle validation tokens according to Graph's protocol. For notifications,
  validate and persist the work to a queue before returning `202`; return a
  failure if persistence fails so Graph can retry. Graph recommends responding
  within three seconds, so measure cold-start behavior and reconcile missed
  notifications rather than assuming delivery is guaranteed.
- Treat the notification as a signal, not as report data or a trusted URL.
  Fetch the message through Graph using the configured mailbox and validated
  message identifier. Process queue items with bounded retries and a poison
  queue for operator review.

### 3. Reporter and attachment validation

- Establish an explicit allowlist from real, reviewed Microsoft, Google and
  other vendor samples. Evaluate sender identity against trustworthy
  authentication results stamped by Microsoft 365, not arbitrary
  sender-supplied headers. Require the authenticated identity to align with
  the configured reporter policy. Document forwarding and mail-flow behavior
  before relying on any header.
- Quarantine messages that fail sender checks; record a reason without parsing
  their attachments. Quarantine invalid reports and alert on persistent
  failures. Provide an operator review and controlled replay process.
- Inspect attachment types and support the ZIP and gzip formats encountered in
  the sample reports, as well as plain XML if needed. Set explicit limits on
  compressed and expanded bytes, expansion ratio, entry count and execution
  time. Reject path traversal, nested archives and unexpected files; do not
  extract to arbitrary filesystem paths.
- Parse XML with DTDs and external entities disabled. Validate required fields,
  dates, counts, IP addresses and the configured policy domain; impose bounds
  on input and field sizes. Treat strings as data when displaying or exporting
  them, including protection against spreadsheet formula injection.
- Preserve the reporter identity and authentication evidence needed for audit,
  but do not claim that authentication proves the accuracy of report contents.

### 4. Data model, deduplication and retention

- Store report metadata separately from its records: reporter, report ID,
  configured policy domain, reporting interval, receipt time and processing
  status. Store source IP, message count, disposition, evaluated SPF/DKIM
  alignment and underlying authentication results for each record.
- Design partition and row keys for the expected reporting queries. Confirm
  Azure Table entity and transaction limits against real reports; avoid assuming
  that an entire report fits in one entity or transaction.
- Use stable report and record identities and idempotent writes so duplicate
  notifications, retries and duplicate report deliveries do not inflate
  counts. Flag conflicting reports with the same identity for review rather
  than silently overwriting them. A report should become visible as complete
  only after all of its records have been persisted.
- Delete parsed data after six months, including records and associated
  metadata. Define the retention clock explicitly during implementation and
  apply separate, documented limits to queue messages, quarantine and any raw
  attachments. Preserve enough status to diagnose failures without keeping
  report content indefinitely.

### 5. Reporting access

The initial reporting tool is undecided. Build a public HTTPS, read-only
reporting interface protected by Microsoft Entra ID rather than distributing
storage account keys. The interface must not expose ingestion operations.

- Register an Entra application for the API, define a delegated read
  permission and reporting access role, and assign access to approved users or
  groups. Where unattended consumers are required, authorize a separate
  service principal through an explicit application role; do not assume it
  inherits user permissions.
- Require access tokens issued for this API and validate their signature,
  issuer, audience and lifetime using supported identity middleware. Authorize
  delegated callers using the required scope and assigned reporting role;
  authorize application-only callers using the intended application role.
  Return `401` for missing or invalid credentials and `403` for authenticated
  callers lacking access.
- Use a least-privilege managed identity for the API's storage reads. Reporting
  users and clients must not receive storage account keys. Do not apply the
  reporting API's Entra policy to the Graph webhook: Graph's validation and
  notification flow has separate requirements.
- User and application authorization does not prevent an authorized user from
  exporting or copying data after retrieval. Avoid implying that client
  application restrictions alone can enforce that.

Prove the authentication, pagination and refresh flow in the chosen Power BI
Desktop or Excel client before committing to a particular API design. Power
Query's Web connector supports several authentication methods, but that alone
does not prove a specific custom API and token flow will work. Document any
manual client configuration and network requirements. Desktop import is not a
live dashboard. Include the interface's costs in the budget estimate.

### 6. Language, operations and cost

- Start with F# and the .NET isolated Functions worker, using the .NET
  Microsoft Graph and Azure SDKs. First validate a supported runtime, build,
  trigger bindings and deployment; Microsoft currently notes that F# support
  for .NET 11 is temporarily unavailable. Consider Python or TypeScript if
  the F# deployment path is not viable.
- Use managed identities and least-privilege storage roles where supported.
  Protect any required secrets and keys, and avoid logging them or report
  contents.
- Monitor subscription expiration, reconciliation, poison queue items,
  ingestion failures and retention jobs. Include a way to identify expected
  reports that stop arriving, without assuming every vendor reports daily.
- Estimate South Central US charges before provisioning, including Functions,
  storage, monitoring, alerts and reporting infrastructure. Avoid always-ready
  instances and paid gateways unless the budget explicitly permits them.
  Configure a budget alert and review actual monthly charges.

### 7. Deployment automation

**Planning only:** no infrastructure, workflow, application deployment or
end-to-end verification exists yet.

- Use infrastructure as code, preferably Bicep, to declare the Function apps,
  hosting, storage, queue, tables, identities, role assignments,
  configuration, monitoring and any required networking. Scope roles to the
  minimum resources and operations required. Provision the read-only
  interface as part of the initial reporting path.
- Use the single GitHub Actions workflow for build, existing tests and
  deployment. Authenticate the deployment job with Azure OIDC, limit
  `id-token: write` to that job, protect its deployment environment, and pin
  third-party actions to reviewed immutable revisions. Avoid long-lived
  deployment credentials. Separate pull-request validation from privileged
  deployment.
- Plan idempotent provisioning and application deployment, including secure
  app settings, queue and storage connections, data-plane roles and webhook
  network restrictions. Use managed identities where supported; document
  justified exceptions. Do not expose deployment secrets in logs.
- Bootstrap the deployment identity and federated trust with an authorized
  administrator. Azure resource deployment does not by itself establish the
  scoped Exchange Online application role assignments or all Entra consent
  and GitHub protections. Script privileged setup where feasible, but document
  required human authorization and any genuinely manual steps in
  [README.md](README.md).
- Before enabling reporting, provision or approve the Entra API registration,
  delegated scope, reporting roles, authorized users or groups, and any
  client registrations or consent required by the verified Power BI and Excel
  flows. Document the administrator roles and exact setup once the integration
  is chosen. Fail clearly if required identity configuration is unavailable.
- Sequence first deployment around the Exchange authorization dependency:
  create application identities, obtain scoped mailbox authorization, deploy
  or enable ingestion, then establish and verify the Graph subscription.
  Make reruns safe and clearly signal incomplete prerequisites; never report
  success before the connection is usable.
- Validate the deployed configuration with an in-scope and out-of-scope
  mailbox check, a subscription and webhook handshake, a queue-to-storage
  report flow, and authorized and unauthorized reporting access. Confirm
  that any firewall restrictions permit the intended Graph and client traffic.
  Run validation without putting real report data or credentials in logs.
- Confirm resource pricing, access restrictions, required administrator
  privileges, and Power BI or Excel authentication compatibility before
  claiming the entire deployment meets the $10 target or is unattended.

## Work items by domain

### Function app consolidation

- ~~Combine the webhook and processor into one F# Functions project while
  retaining their source folders and trigger definitions.~~
- ~~Update local configuration, editor tasks and documentation for the
  shared app; verify the build and generated trigger metadata.~~
- [ ] Verify both triggers and the queue-to-processor flow in a running host.

### Deployment automation

- [ ] Implement idempotent infrastructure provisioning and app deployment.
- [ ] Verify first deployment, reruns and recovery from incomplete setup.
- [ ] Automate Entra setup where permitted and document required approvals.

### Security and identity

- [ ] Implement and verify least-privilege identities, scopes and network rules.
- [ ] Verify webhook identity and resource validation with human-authored tests.
- [ ] Establish a trustworthy Microsoft 365 authentication-result boundary,
  including forwarding and spoofed header handling.
- [ ] Protect the daily reporting endpoint with Entra token validation and
  reporting authorization without changing the Graph webhook policy.
- ~~Add the Entra discovery challenge needed by Excel's Web connector.~~
- [ ] Verify reporter authentication against approved and rejected examples
  with human-authored tests before enabling the processor.
- [ ] Verify user and service identity authorization and denial of invalid or
  unauthorized tokens.
- [ ] Document any remaining manual approval or configuration steps.

### CI and delivery

- [ ] Implement one protected GitHub Actions workflow for validation and
  deployment using OIDC.
- ~~Fix the Function App deployment package and verify its generated
  function metadata before deployment.~~
- [ ] Verify function discovery in Azure after deploying the corrected package.

### Reporting

- ~~Document administrator setup and the source of each reporting setting.~~
- [ ] Implement daily DMARC totals for 1-180 UTC dates, including today;
  assign multi-day reports to their start date and flag them, and return zero
  counts for dates without reports.
- [ ] Document the endpoint, configuration, and reporting limitations.
- [ ] Validate an authenticated read-only interface with the chosen Power BI
  or Excel client and document the connection and refresh procedure.

### Local development

- ~~Document DefaultAzureCredential setup for local and Azure environments.~~
- [ ] Provide and document local configuration, startup, initialization and
  shutdown for each app, including safe Azurite defaults.
- [ ] Verify local storage behavior and separately validate Azure RBAC and
  networking against an isolated development environment.
- [ ] Document and verify local Graph and reporting authentication flows
  without relying on production identities or resources.

### DMARC mail webhook

- [ ] Verify queue delivery and failure behavior with human-authored tests.
- [ ] Validate real Graph notification formats, cold starts and deployed hosting.
- [ ] Manually validate lifecycle delivery, recreation and Inbox recovery in
  Azure, including expired delta-checkpoint handling.

### Shared queue configuration

- ~~Use and document one `IngestionQueueConnection` setting family for the
  webhook producer and queue-triggered processor, including local and Azure
  identity-based configuration.~~

### DMARC processing

- ~~Consume and validate queue messages, then fetch mailbox attachments from Graph.~~
- ~~Parse bounded DMARC archives and XML, and persist idempotent report data.~~
- ~~Document configuration and build the processor.~~
- [ ] Validate real report formats, queue retries, Graph permissions and Table
  persistence using human-authored tests and approved samples.
- [ ] Implement quarantine, operator review and controlled replay.
- [ ] Implement retention and verify Azure deployment.

## Delivery phases

1. **Discovery:** Review representative reports and mailbox authentication
   headers; decide trusted reporters, reporting-client integration, limits and
   retention clock. Confirm licensing, permissions, pricing and region support.
2. **Parser:** Implement bounded archive and XML handling, domain validation,
   and report identity; use human-authored tests and sanitized fixtures for
   validation.
3. **Ingestion:** Add scoped Graph access, webhook, queue, subscription
   management, reconciliation and idempotent persistence.
4. **Operations:** Add quarantine, replay, retention, monitoring and
   least-privilege configuration.
5. **Reporting and deployment:** Build and verify the read-only interface,
   connect the selected reporting tool, automate deployment and document
   remaining manual setup and refresh procedures.

Tests are authored by people, not agents. Agents should run existing tests and
work with the user to respond to failures or revise broken tests, as described
in [AGENTS.md](AGENTS.md).

## Acceptance checks

- A valid report from each approved sample reporter produces correct
  count-weighted totals and preserves its report period and source details.
- Spoofed or unapproved senders, wrong-domain reports, unsafe archives and
  malformed XML are quarantined and never appear as accepted dashboard data.
- Duplicate notifications, duplicate report deliveries and worker retries do
  not change totals. Conflicting report identities are flagged.
- A simulated missed notification is recovered through reconciliation, and
  subscription renewal and lifecycle failure paths generate actionable alerts.
- Partial writes never make an incomplete report appear complete; poison
  messages can be reviewed and replayed safely.
- Retention removes all associated parsed records after the configured
  six-month period, including any reporting copy.
- The chosen Power BI or Excel workflow refreshes successfully with the
  intended permissions, and the monthly cost estimate is reviewed against the
  $10 target before deployment.
- The reporting API accepts an authorized Entra identity and rejects missing,
  invalid, wrong-audience or unauthorized tokens without exposing storage keys.
  Verify a separately authorized service identity if unattended access is
  enabled.
- After documented bootstrap and administrator approvals, a protected workflow
  provisions, connects and deploys the solution; reruns are safe and a failed
  prerequisite is reported rather than silently skipped.

## References

- [Microsoft Graph webhook delivery](https://learn.microsoft.com/en-us/graph/change-notifications-delivery-webhooks)
- [Outlook change notifications and shared mailbox permissions](https://learn.microsoft.com/en-us/graph/outlook-change-notifications-overview)
- [Exchange Online application RBAC](https://learn.microsoft.com/en-us/exchange/permissions-exo/application-rbac)
- [Graph message delta queries](https://learn.microsoft.com/en-us/graph/delta-query-messages)
- [Azure Table Storage Power Query connector](https://learn.microsoft.com/en-us/power-query/connectors/azure-table-storage)
- [Power Query Web connector](https://learn.microsoft.com/en-us/power-query/connectors/web/web)
- [GitHub Actions OIDC authentication to Azure](https://learn.microsoft.com/en-us/azure/developer/github/connect-from-azure-openid-connect)
- [Deploy Azure Functions using GitHub Actions](https://learn.microsoft.com/en-us/azure/azure-functions/functions-how-to-github-actions)
- [Azure Functions Flex Consumption](https://learn.microsoft.com/en-us/azure/azure-functions/flex-consumption-plan)
- [.NET isolated Functions worker](https://learn.microsoft.com/en-us/azure/azure-functions/dotnet-isolated-process-guide)
