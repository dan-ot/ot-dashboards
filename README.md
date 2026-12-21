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
interface rather than sharing storage account keys. Future sources could
include Azure Monitor or Application Insights log counts, but those sources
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

## Deployment and manual setup

**Status:** deployment automation, Function apps and the reporting interface
are planned, not implemented. The steps below describe the intended setup;
there is no workflow or deploy command to run yet.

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
4. **Approve reporting access.** An identity administrator configures or
   approves the reporting API's application identity, permissions and
   authorized users or groups as required by the eventual authentication
   design. Confirm organizational consent policies before enabling access.
5. **Supply configuration.** Provide the mailbox object ID, domain, approved
   reporter identities, retention settings and other deployment parameters.
   Review real mail authentication results and forwarding behavior before
   enabling automatic acceptance. Store secrets in an approved secret store,
   not in the repository or workflow logs.

The initial deployment may need to pause between provisioning identities and
enabling mailbox ingestion until the Exchange authorization above is complete.
Automation must report that state clearly and resume safely; it must not claim
success while the mailbox connection is unavailable.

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
