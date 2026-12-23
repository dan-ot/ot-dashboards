# Reporting dashboard

## Purpose

Turn DMARC aggregate reports received in a shared Microsoft 365 mailbox into
data that can be explored in Power BI Desktop or Excel. A custom website may be
added later.

The initial deployment covers one domain. Additional domains will most likely
use separate deployments and dashboards rather than a combined dashboard.

## Expected workload

- Approximately one or two aggregate report emails per day.
- Microsoft and Google are the main expected reporters; other vendors may send
  reports.
- Keep parsed report data for six months.
- Target Azure region: South Central US.
- Target Azure cost: less than $10 per month. This is a goal, not a confirmed
  estimate.
- Preferred implementation language: F#. Python or TypeScript are acceptable
  alternatives if support or operational considerations warrant them.

## Project direction

The initial Azure Function app contains two kinds of function:

- **Ingest** functions receive or discover data and enqueue standardized messages.
- **Process** functions validate and transform data for storage and reporting.

They are built and deployed together from
[src/DashboardFunctions.fsproj](src/DashboardFunctions.fsproj), while their
source files remain in separate folders. Each function retains its own trigger;
the queue continues to decouple ingestion from processing.

The initial reporting path will use an authenticated, read-only **data**
interface protected by Microsoft Entra ID rather than sharing storage account
keys. Future sources could include Azure Monitor or Application Insights log
counts, but those sources
are not part of the initial DMARC work. The shared app's functions have one
deployment, configuration and security boundary; its identity needs the
permissions required by both functions. The reporting interface remains
separately secured. All apps will live in this repository and share one GitHub
Actions CI and deployment workflow.

The intended repository layout is:

```text
dashboards/
├── README.md
├── PLAN.md
├── AGENTS.md
├── .github/workflows/       # One CI workflow
├── contracts/messages/      # Language-neutral queue message schemas
├── src/
│   ├── DashboardFunctions.fsproj # Shared Function app
│   ├── Program.fs           # Shared worker entry point
│   ├── host.json            # Shared Functions host configuration
│   ├── ingest/dmarc-mail/   # Mailbox notifications and reconciliation
│   ├── process/dmarc/       # Validate, parse and store DMARC reports
│   ├── routing/             # Future: route work to processors
│   ├── data/                # Read-only reporting interface
│   └── shared/dotnet/       # Shared .NET code when needed
├── tests/
│   ├── ingest/
│   ├── process/
│   ├── contracts/
│   └── fixtures/            # Sanitized samples
└── infra/                   # Azure infrastructure definitions
```

This is a target layout, not a requirement to create empty folders.
See [PLAN.md](PLAN.md) for queue routing and deployment details, and
[AGENTS.md](AGENTS.md) for agent instructions.

## Local Environment

**Status:** the DMARC mail webhook, subscription maintenance and an initial
queue processor are implemented. Reporter authentication is stubbed, and
real Graph delivery, recovery, report samples and Table persistence remain
unverified. The reporting interface and infrastructure provisioning are not
yet implemented.

### Tools

- **.NET SDK:** Install an SDK capable of building .NET 10 and the .NET 10
  runtime. The webhook uses F# and the isolated .NET Functions worker.
- **Azure Functions Core Tools v4:** Install the local `func` host using the
  [Core Tools instructions](https://learn.microsoft.com/en-us/azure/azure-functions/functions-run-local).
  Check it with `func --version`. Visual Studio or VS Code tooling can help,
  but an editor is optional.
- **Azure Storage:** Run [Azurite](https://learn.microsoft.com/en-us/azure/storage/common/storage-install-azurite)
  locally for Blob, Queue and Table services, or use an isolated Azure Storage
  account. The Functions host needs storage as well as the application's
  queue and tables. Azurite can be installed with the VS Code extension,
  Node.js/npm or Docker; Node.js or Docker is only needed for the corresponding
  installation method. Azure Storage Explorer is optional for inspecting data.
- **Reporting client:** To check a dashboard, install the chosen supported
  version of Excel or Power BI Desktop and sign in with an authorized account.
  The exact connector and refresh setup are not yet established.

### Local storage and configuration

Start all three Azurite services before starting the Functions host. In
VS Code, install the Azurite extension and run **Azurite: Start** from the
command palette. Its default loopback ports are `10000` for Blob, `10001` for
Queue and `10002` for Table; make sure they are available. When using the
default local account and ports, `UseDevelopmentStorage=true` is the standard
connection-string shorthand for Azurite, including for
`AzureWebJobsStorage`. The webhook and processor settings are documented below.

Azurite's Table support is in preview and its behavior differs from Azure
Storage. Its development account uses a publicly known key: bind the emulator
to loopback, use synthetic data and never use this account or key in
production. Local emulator access does not prove that Azure managed identity,
RBAC, firewall settings or production storage behavior are correct; those
require separate validation against an isolated Azure environment.

Copy [src/local.settings.example.json](src/local.settings.example.json) to
`src/local.settings.json` and configure both functions there. This file can
contain secrets and must not be committed. Use local-only configuration or an
approved secret store, and never copy production credentials or real reports
into the repository. The shared host uses HTTP port `7071` by default.
Configure both queue connections to use the same storage account and queue.

### Identity, mailbox and network access

- **Credential selection:** Graph and identity-based Queue and Table SDK
  clients use `DefaultAzureCredential`. It tries credential sources in order;
  environment credentials can take precedence over managed identity and
  developer sign-ins. Each client selects its credential independently.
  Remove the old `GraphCredential` setting: it is no longer used. See the
  [credential chain documentation](https://learn.microsoft.com/dotnet/azure/sdk/authentication/credential-chains).
- **Offline development:** Azurite alone can support local storage work; it
  does not emulate Microsoft Graph, Entra ID or real mailbox delivery.
  Standalone parser and storage workflows should use sanitized, synthetic
  inputs where the implementation supports them.
- **Live mailbox integration:** Internet access, a Microsoft 365 tenant and a
  designated development mailbox are required. An administrator must grant
  the development application identity appropriately scoped Exchange
  `Application Mail.Read` access with administrator consent. For example,
  configure a development service principal for `EnvironmentCredential`
  with `AZURE_TENANT_ID`, `AZURE_CLIENT_ID` and
  `AZURE_CLIENT_CERTIFICATE_PATH` (a PEM or PFX containing the certificate
  and private key), and set
  `AZURE_TOKEN_CREDENTIALS=EnvironmentCredential` to select it. Protect the
  certificate and any password outside the repository. Alternatively, sign
  Azure CLI in as the appropriately scoped development application and set
  `AZURE_TOKEN_CREDENTIALS=AzureCliCredential`. A developer's personal
  sign-in does not provide app-only mailbox access. Verify the selected
  identity can access the designated mailbox before processing.
- **Graph webhook delivery:** Graph requires a publicly reachable HTTPS
  endpoint; `localhost` alone cannot receive its notifications. Live local
  webhook validation therefore needs an approved HTTPS tunnel or a deployed
  development endpoint, a development subscription and the same notification
  validation protections. Do not expose the reporting API or emulator through
  a tunnel without an explicit secure configuration. Remove the development
  subscription and close the tunnel when finished.
- **Reporting authentication:** Real client sign-in requires network access to
  Entra, a development API registration and appropriate user or service
  permissions and consent. Cloud App Service authentication is not
  automatically present in a local Functions host, so the local
  implementation must provide and validate an equivalent secure auth path
  before claiming end-to-end authorization works. Power BI and Excel
  compatibility with that path is still unverified.
- **Optional Azure access:** If using real Azure Storage or other Azure
  services, grant the selected development identity scoped storage data
  permissions. For storage-only work, an approved developer account signed in
  with `az login` can be used; constrain the chain with
  `AZURE_TOKEN_CREDENTIALS=AzureCliCredential` if appropriate. Network
  restrictions and Azure charges may apply; do not point local runs at
  production resources by default.

### Azure environment identity

Enable the Function App's managed identity and grant it the required Graph
application permissions and administrator consent, with Exchange mailbox
access scoped to the intended mailbox. Grant Queue and Table data-plane roles
at the narrowest practical scope; the webhook must send messages, the queue
trigger must process messages and handle the poison queue, and the processor
must read and write the existing tables.

Set `AZURE_TOKEN_CREDENTIALS=ManagedIdentityCredential` in the Function App
settings to restrict the SDK credential chain to managed identity and avoid
unexpected environment or developer credentials. This setting requires
Azure.Identity 1.15.0 or later. System-assigned identity is used by default;
for a user-assigned identity, attach it to the app and set `AZURE_CLIENT_ID`
to its client ID. Do not configure conflicting service-principal credentials.
The queue trigger and webhook queue producer share the
`IngestionQueueConnection` setting family, including its identity-based
connection settings. For a user-assigned identity, configure
`IngestionQueueConnection__credential=managedidentity` and
`IngestionQueueConnection__clientId`. The Functions host storage connection
`AzureWebJobsStorage` remains separate. See the
[Functions identity-based connection guidance](https://learn.microsoft.com/azure/azure-functions/functions-reference#configure-an-identity-based-connection)
and [host storage guidance](https://learn.microsoft.com/azure/azure-functions/functions-reference#connecting-to-host-storage-with-an-identity).
Verify identity, permissions and networking in an isolated Azure environment
before deployment.

### DMARC mail webhook

The webhook source is in [src/ingest/dmarc-mail](src/ingest/dmarc-mail).
In the shared local settings, set:

- `GraphTenantId` and `GraphMailboxId`: tenant and monitored mailbox object
  IDs as GUIDs. `GraphSubscriptionId` is no longer used.
- `GraphClientState`: use a cryptographically random value of 32 to 128
  characters; length alone does
  not ensure entropy. Store production values in an approved secret store.
- `GraphNotificationUrl`: the publicly reachable HTTPS URL ending in
  `/api/graph/mail`, without a query string.
- `GraphStateTableName`: an existing Azure Table used for subscription state,
  lifecycle events and the Inbox delta checkpoint. Configure
  `TableConnectionString` or `TableServiceUri` as for the processor, and
  grant the Function identity read and write access to this table.
- `IngestionQueueName`: an existing Azure Storage Queue name.
- `IngestionQueueConnection`: use the local emulator connection string, or
  omit it and set `IngestionQueueConnection__queueServiceUri` to the HTTPS
  queue service endpoint (without a queue path) for identity-based access.
  Optionally set `IngestionQueueConnection__credential=managedidentity` and
  `IngestionQueueConnection__clientId` for a user-assigned identity. These
  settings are shared with the queue trigger. Grant the selected identity
  the minimum queue data-plane role needed to add messages.
- `AzureWebJobsStorage`: the Functions host storage connection. Production
  host storage identity and permissions must be configured separately.

The [local settings example](src/local.settings.example.json) uses a flat
`IngestionQueueConnection` connection string for Azurite. For identity-based
access, replace that setting with the nested keys written using double
underscores in `local.settings.json`:

```json
{
  "Values": {
    "IngestionQueueName": "dmarc-ingest",
    "IngestionQueueConnection__queueServiceUri": "https://<storage-account>.queue.core.windows.net"
  }
}
```

For a local run, omit `__credential` and `__clientId` to use
`DefaultAzureCredential` (for example, your signed-in Azure CLI identity).
In the Azure portal, open the Function App's **Settings > Environment
variables** and add these as individual application settings:

- `IngestionQueueName` = `dmarc-ingest`
- `IngestionQueueConnection__queueServiceUri` =
  `https://<storage-account>.queue.core.windows.net`
- `IngestionQueueConnection__credential` = `managedidentity`
- For a user-assigned identity only,
  `IngestionQueueConnection__clientId` = its client ID. Attach that identity
  to the Function App.

Grant the identity the required Storage Queue data permissions, then save the
settings. Do not also set the flat `IngestionQueueConnection` value in
identity-based mode.

Start Azurite, create the queue (for example with
`az storage queue create --name dmarc-ingest --connection-string "UseDevelopmentStorage=true"`),
then from the `src` directory run `dotnet build` and `func start`. The endpoint
is `POST /api/graph/mail`. Stop the host with Ctrl+C and stop Azurite using
the method used to start it. Queue contents can be inspected with Azure
Storage Explorer. A `404` from the queue means it has not been created or the
configured queue name/connection is wrong.

The `GraphSubscriptionMaintenance` timer creates an Inbox-only subscription
for **created** messages without resource data, using the same endpoint for
change and lifecycle notifications. It adds an instance query parameter to
the configured URL and stores the subscription ID in the state table. The
identity selected by `DefaultAzureCredential` must be authorized to create,
renew and read the subscription and mailbox. Remove the old manually created
subscription separately; existing subscriptions cannot be updated to add a
lifecycle URL. Do not change the client-state secret or notification URL
without replacing the existing subscription and resetting its state.

The timer runs every five minutes. It renews and reauthorizes subscriptions,
recreates removed or expired subscriptions, and uses Inbox delta queries to
enqueue missed messages. The first synchronization establishes a baseline
without replaying existing mail; mail received during this initial baseline
can be missed. Subsequent synchronization can enqueue duplicates. Lifecycle
events are stored before acknowledgement and retried on later timer runs.
When Graph rejects an expired delta checkpoint, the Function logs an error
and starts a new baseline on the next run; messages in the gap may be missed.
Monitor Function errors, timer execution and queue processing; automatic
alerting and IP restrictions are not implemented. The example settings
disable the timer until an explicitly configured development environment is
ready.

The webhook accepts Graph's slash and OData-key mailbox message resource
forms, using the mailbox object ID. Verify actual notification payloads and
recovery behavior in the intended environment before relying on delivery.

The function validates each notification before sending any batch item,
returns `202` only after all queue sends succeed, and returns a failure if
they do not. Retried batches may create duplicates; see the
[message contract](contracts/messages/README.md). Local checks do not prove
deployed identity, network restrictions, Graph delivery or cold-start timing.

### DMARC processor

The queue-triggered function source is in [src/process/dmarc](src/process/dmarc).
**Do not use this processor with production mail yet.** The authentication
checks assume original inbound messages are delivered directly through
Microsoft 365 and cannot be inserted or modified by untrusted mailbox writers.
The samples do not establish that the tenant's mail flow protects the
authentication header from spoofing. Validate that boundary and exercise
approved, spoofed, forwarded and missing-header messages before enabling
the processor; keep it disabled if the boundary cannot be established.

The processor fetches the sender and internet headers through Graph before
retrieving attachments. It requires exactly one From and one
`Authentication-Results` header, matching Graph's sender to an approved
address, and an `mx.microsoft.com` result with DMARC pass for the configured
From domain and DKIM pass for the configured DKIM domain. Missing, ambiguous
and unexpected results fail processing. This is intentionally conservative:
forwarded messages and other legitimate formats can be rejected. ARC results
and sender-supplied headers are not independently trusted.

Manually maintain approved senders and their exact domains in
[reporter-settings.json](src/process/dmarc/reporter-settings.json); the file
is copied to the build and publish output. The included Google and Microsoft
entries reflect the reviewed samples, including Microsoft's different DKIM
domain. Review these entries before use. The `mailFlowVerified` setting defaults
to `false` and prevents processing; set it to `true` only after verifying the
stated mail-flow boundary, including that forged authentication results cannot
be accepted as the receiving tenant's own result. Changing this file requires
rebuilding and redeploying the app. Newly saved reports record the sender, domains and
`ReporterVerified = true` after these checks; existing unverified reports are
not upgraded automatically. This flag is meaningful only if the stated
mailbox and header trust assumptions have been verified.

In the shared local settings, set:

- `AzureWebJobs.ProcessDmarcMail.Disabled`: the example is `true`. Change
  it to `false` only when intentionally processing development samples.
- `IngestionQueueName` and `IngestionQueueConnection`: the same queue and
  connection settings used by the webhook. For Azure managed identity, omit
  the connection string and configure
  `IngestionQueueConnection__queueServiceUri` with the HTTPS queue service
  endpoint (without a queue path); grant the shared identity the queue
  data-plane permissions needed for processing and the poison queue.
- `GraphTenantId` and `GraphMailboxId`: the same IDs configured on the
  webhook. The processor rejects queue references to a different tenant or
  mailbox.
- Graph authentication uses `DefaultAzureCredential`; configure an
  appropriately scoped application identity as described above.
- `DmarcPolicyDomain`: the expected reported domain.
- `TableConnectionString`: local Azurite storage, or omit it and set
  `TableServiceUri` to an HTTPS Table service endpoint. The latter uses the
  identity selected by `DefaultAzureCredential` and requires Table data read
  and write access. `ReportsTableName` and `RecordsTableName` name existing
  tables.

Start Azurite and create the queue as above. Create the tables, for example
with `az storage table create --name DmarcReports --connection-string "UseDevelopmentStorage=true"`
and the same command with `--name DmarcRecords`. With approved development
Graph access and settings in place, run `dotnet build` and `func start` from
the `src` directory. This is the same host used by the webhook. Stop it with
Ctrl+C and stop Azurite when finished. Graph access cannot be exercised offline.

The processor accepts ZIP containing one XML file, gzip or plain XML. It
limits each compressed attachment to 5 MiB, expanded content to 20 MiB and
100 times the attachment size, and each report to 10,000 records. It prohibits
DTDs, checks the policy domain and bounds field sizes. These initial limits
and formats have not been validated against the real samples.

Report metadata and records use separate tables, with a SHA-256 report
identity as their shared partition key. Record row keys are stable indexes.
An identical retry is idempotent; a different XML payload with the same
reporter, report ID and domain is treated as a conflict and fails for
operator review. The metadata starts as `Pending` and becomes `Complete` only
after all records are written; periodic checkpoints allow a retry to resume.
Any future reader must join records to metadata and exclude pending reports.
Fields in Table Storage are untrusted
data and must be escaped appropriately for displays and spreadsheet exports.
The authentication-results fields in the report describe reported mail
traffic; they do not authenticate the reporter.

Failures are retried up to five times and then sent to the Functions poison
queue. Partial records may remain pending and require investigation or replay.
There is no dedicated quarantine, automated retention, alerting or replay
interface yet. Monitor poison messages and Table access, and do not assume the
six-month retention requirement is already enforced.

## Deployment and manual setup

**Status:** A GitHub Actions workflow publishes the Function project and deploys
it to the existing `dashboard` Function App using OIDC. It requires the Azure
login secrets and a compatible, configured Function App. Infrastructure
provisioning and the reporting interface are not yet implemented; the steps
below describe the intended complete setup.

The goal is for GitHub Actions to provision Azure resources, configure their
connections and deploy the apps using infrastructure as code and OpenID
Connect (OIDC). It should not require manual Azure service-to-service wiring
on each deployment. Full unattended operation still requires an initial
trusted identity, administrator approvals and organization-specific settings.

### One-time administrator actions

1. **Prepare the environments.** Choose the Azure subscription, tenant,
   resource group, GitHub repository and protected GitHub deployment
   environment. Identify the shared mailbox, monitored domain, approved
   reporters and reporting users. Review the projected cost in South Central
   US and approve the deployment.
2. **Bootstrap GitHub's Azure access.** An Azure administrator creates or
   authorizes a deployment identity, gives it the least Azure permissions
   needed to deploy resources and their role assignments, and creates a
   federated credential restricted to the intended repository and deployment
   environment. A GitHub administrator configures the environment, any
   required reviewers, and the Azure client, tenant and subscription IDs.
   The workflow will request OIDC tokens; no long-lived Azure deployment secret
   is intended. Role-assignment permissions require particular care because
   ordinary resource deployment permissions may not include them.
3. **Authorize mailbox access.** After the application identities exist, an
   Exchange administrator creates the Exchange service-principal references
   and a scope limited to the shared mailbox, then assigns
   `Application Mail.Read` to each identity that actually reads the mailbox.
   Audit separate Entra grants for unscoped mail access and verify that the
   identity can access the intended mailbox but not an unrelated mailbox.
   These Exchange operations can be scripted for an authorized administrator;
   they are not automatically available through Azure resource deployment.
4. **Set up reporting access.** An Entra administrator registers or approves
   the reporting API application and its delegated permission and reporting
   role, assigns authorized users or groups, and approves any required client
   application permissions and consent. If unattended access is needed, grant
   a separate service identity an explicitly scoped application role. The exact
   registrations and permissions depend on the verified Power BI and Excel
   authentication flow. These steps may be automated with sufficient
   privileges, but administrator approval and any organization-specific manual
   steps must be documented before deployment.
5. **Supply configuration.** Provide the mailbox object ID, domain, approved
   reporter identities, retention settings and other deployment parameters.
   Review real mail authentication results and forwarding behavior before
   enabling automatic acceptance. Store secrets in an approved secret store,
   not in the repository or workflow logs.

The initial deployment may need to pause between provisioning identities and
enabling mailbox ingestion or reporting until the Exchange and Entra
authorizations above are complete. Automation must report that state clearly
and resume safely; it must not claim success while either connection is
unavailable.

### After deployment

- An administrator checks the deployed webhook, subscription renewal, mailbox
  scope, queue processing, alerts, retention and reporting authorization.
  Supply a representative approved report and verify it reaches the dashboard.
- Each reporting user connects Power BI Desktop or Excel to the authenticated
  read-only interface and configures refresh. The exact connector, login and
  refresh steps must be verified and documented during implementation; a
  custom API does not automatically guarantee Power Query compatibility.
- Administrators review alerts, reporter allowlists and actual costs. Later
  deployments should run through the same protected GitHub workflow without
  manually recreating service connections.

## Reporting access

The reporting API will have a public HTTPS endpoint, but its data will not be
public. Excel, Power BI or a future website must obtain an Entra access token
for the API. The API will validate the token and authorize the signed-in user
against the configured reporting permissions. A separate service identity can
be granted read-only access for unattended clients when needed.

The API will use its own least-privilege managed identity to read storage;
reporting clients will not receive storage account keys. Missing or invalid
credentials should receive `401`, and authenticated callers without the
required access should receive `403`. The reporting API and the Graph webhook
have different authentication requirements and must not share an access policy
that breaks Graph validation or exposes reporting data.

Authorization controls who can retrieve data, but cannot prevent an authorized
user from copying or exporting data once received. The actual Entra sign-in
and refresh flow must be verified separately in Power BI and Excel.

## DMARC concepts

An aggregate report describes email observed by a reporting organization over a
time interval. It includes the policy domain and one or more records describing
message counts, source IP addresses, authentication results, and the reported
disposition.

Each record can represent many messages. Dashboard totals must **sum the
record's message count**, not count records or report emails. Reported SPF and
DKIM authentication results should remain distinguishable from the evaluated
DMARC alignment results. Reports are observations supplied by third parties,
not independent proof of each underlying message.

The initial dashboard should support:

- Filtering by reporting period, reporting organization, source IP and
  disposition.
- Message counts and trends by disposition and by SPF/DKIM alignment result.
- Investigating which sources and reporters contribute to failures.
- Identifying duplicate, rejected, quarantined or failed reports separately
  from successfully processed data.

Report periods may overlap, arrive late, or contain corrections. The dashboard
must preserve report identity and reporting periods rather than assume that
each message represents a complete, unique day of data.

## Trust and safety requirements

- Only reports for the configured domain and from explicitly approved
  reporters should be accepted automatically.
- An email's visible sender address alone is not sufficient proof of origin.
  Reporter checks must use trustworthy Microsoft 365 authentication results
  and approved sender identities.
- Attachments and all fields within a report are untrusted, even when the
  sender is approved. Unsafe or invalid reports must not enter the dashboard.
- Unexpected or unauthenticated messages and invalid reports should be
  quarantined for review, with clear reasons.
- Access to mailbox contents, parsed data and retained raw material must be
  limited to authorized identities. Logs should avoid message bodies,
  attachment contents and secrets.

## Planning and open decisions

See [PLAN.md](PLAN.md) for the proposed architecture, delivery phases and
validation criteria. The initial reporting tool and the read-only interface's
Power BI and Excel authentication and refresh design remain open decisions.
