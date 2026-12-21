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

The repository will contain two main kinds of Azure Function app:

- **Ingest** apps receive or discover data and enqueue standardized messages.
- **Process** apps validate and transform data for storage and reporting.

The initial reporting path will use an authenticated, read-only **data**
interface protected by Microsoft Entra ID rather than sharing storage account
keys. Future sources could include Azure Monitor or Application Insights log
counts, but those sources
are not part of the initial DMARC work. Function apps should generally use
closely aligned languages, such as .NET languages, without requiring every app
to use the same runtime. All apps will live in this repository and share one
GitHub Actions CI and deployment workflow.

The intended repository layout is:

```text
dashboards/
├── README.md
├── PLAN.md
├── AGENTS.md
├── .github/workflows/       # One CI workflow
├── contracts/messages/      # Language-neutral queue message schemas
├── src/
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

**Status:** the DMARC mail webhook is implemented. Its queue consumer,
subscription management, reporting interface and deployment are not yet
implemented. Queue delivery and real Graph integration still need validation.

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

Start all three Azurite services before starting the Functions hosts. In
VS Code, install the Azurite extension and run **Azurite: Start** from the
command palette. Its default loopback ports are `10000` for Blob, `10001` for
Queue and `10002` for Table; make sure they are available. When using the
default local account and ports, `UseDevelopmentStorage=true` is the standard
connection-string shorthand for Azurite, including for
`AzureWebJobsStorage`. The webhook's queue settings are documented below;
table settings remain to be defined.

Azurite's Table support is in preview and its behavior differs from Azure
Storage. Its development account uses a publicly known key: bind the emulator
to loopback, use synthetic data and never use this account or key in
production. Local emulator access does not prove that Azure managed identity,
RBAC, firewall settings or production storage behavior are correct; those
require separate validation against an isolated Azure environment.

Each Function app will need its own local settings and possibly a separate
host process. `local.settings.json` can contain secrets and must not be
committed. Use local-only configuration or an approved secret store, and
never copy production credentials or real reports into the repository.
Functions Core Tools defaults to HTTP port `7071`; concurrent HTTP apps need
different available ports. Any nondefault storage endpoints and required queue
or table names must be configured consistently across the apps.

### Identity, mailbox and network access

- **Offline development:** Azurite alone can support local storage work; it
  does not emulate Microsoft Graph, Entra ID or real mailbox delivery.
  Standalone parser and storage workflows should use sanitized, synthetic
  inputs where the implementation supports them.
- **Live mailbox integration:** Internet access, a Microsoft 365 tenant and a
  designated development mailbox are required. An administrator must grant
  the development application identity appropriately scoped Exchange
  `Application Mail.Read` access. Do not assume a developer's personal
  sign-in or a production managed identity automatically grants local Graph
  app-only access. The local credential method and required settings remain
  to be selected and documented.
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
  services, use an approved development account, sign in with an
  implementation-supported tool such as Azure CLI, and obtain the necessary
  scoped data permissions. Network restrictions and Azure charges may apply;
  do not point local runs at production resources by default.

### DMARC mail webhook

The app is in [src/ingest/dmarc-mail](src/ingest/dmarc-mail). Copy
its [local settings example](src/ingest/dmarc-mail/local.settings.example.json)
to `local.settings.json` in that directory and fill in the values. The local
settings file is ignored by Git; do not commit secrets. Set:

- `GraphTenantId`, `GraphMailboxId` and `GraphSubscriptionId`: tenant,
  monitored mailbox object ID and current subscription ID as GUIDs.
- `GraphClientState`: the same secret used to create the subscription. Use
  a cryptographically random value of 32 to 255 characters; length alone does
  not ensure entropy. Store production values in an approved secret store.
- `IngestionQueueName`: an existing Azure Storage Queue name.
- `IngestionQueueConnectionString`: a local emulator connection string, or
  omit it and set `IngestionQueueServiceUri` to the HTTPS queue service
  endpoint for the app's system-assigned managed identity. Grant that identity
  the minimum queue data-plane role needed to add messages.
- `AzureWebJobsStorage`: the Functions host storage connection. Production
  host storage identity and permissions must be configured separately.

Start Azurite, create the queue (for example with
`az storage queue create --name dmarc-ingest --connection-string "UseDevelopmentStorage=true"`),
then from the app directory run `dotnet build` and `func start`. The endpoint
is `POST /api/graph/mail`. Stop the host with Ctrl+C and stop Azurite using
the method used to start it. Queue contents can be inspected with Azure
Storage Explorer. A `404` from the queue means it has not been created or the
configured queue name/connection is wrong.

Configure Graph for **created** messages without resource data and with the
same client state. The subscription ID must be configured after creation;
the endpoint accepts the validation handshake before that ID is available.
This initial implementation supports Graph's slash and OData-key mailbox
message resource forms, using the mailbox object ID. Verify the actual payload
from the intended subscription before relying on delivery. The endpoint does
not implement lifecycle notifications, subscription renewal, reconciliation,
IP restrictions, a queue consumer or report processing.

The function validates each notification before sending any batch item,
returns `202` only after all queue sends succeed, and returns a failure if
they do not. Retried batches may create duplicates; see the
[message contract](contracts/messages/README.md). Local checks do not prove
deployed identity, network restrictions, Graph delivery or cold-start timing.

## Deployment and manual setup

**Status:** deployment automation and the reporting interface are planned,
not implemented. The steps below describe the intended setup; there is no
workflow or deploy command to run yet.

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
