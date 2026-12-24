namespace DmarcProcessor

open System
open System.Text.Json
open System.Threading
open Azure
open Azure.Data.Tables
open Azure.Identity

module Storage =
    let private clients () =
        let connection = Environment.GetEnvironmentVariable("TableConnectionString")
        let uri = Environment.GetEnvironmentVariable("TableServiceUri")
        let service =
            match String.IsNullOrWhiteSpace(connection), String.IsNullOrWhiteSpace(uri) with
            | false, true -> TableServiceClient(connection)
            | true, false ->
                let endpoint = Uri(uri, UriKind.Absolute)
                if endpoint.Scheme <> Uri.UriSchemeHttps then
                    invalidOp "TableServiceUri must use HTTPS."
                TableServiceClient(endpoint, DefaultAzureCredential())
            | _ -> invalidOp "Configure exactly one of TableConnectionString or TableServiceUri."
        service.GetTableClient(Domain.required "ReportsTableName"),
        service.GetTableClient(Domain.required "RecordsTableName")

    let private tableClients = lazy (clients ())

    let getTableClients () = tableClients.Value

    let save (report: Domain.Report) (evidence: Authentication.Evidence) (receivedAt: DateTimeOffset) (cancellationToken: CancellationToken) =
        task {
            let reports, records = tableClients.Value
            let identity = JsonSerializer.Serialize([| report.Organization; report.ReportId; report.Domain |])
            let reportKey = Domain.hashString identity
            let metadata = TableEntity(reportKey, "report")
            metadata.Add("Organization", report.Organization)
            metadata.Add("ReporterEmail", report.ReporterEmail)
            metadata.Add("ReportId", report.ReportId)
            metadata.Add("PolicyDomain", report.Domain)
            metadata.Add("PeriodBegin", report.PeriodBegin)
            metadata.Add("PeriodEnd", report.PeriodEnd)
            metadata.Add("ReceivedAt", receivedAt)
            metadata.Add("ContentHash", report.ContentHash)
            metadata.Add("RecordCount", report.Records.Length)
            metadata.Add("NextRecordIndex", 0)
            metadata.Add("ReporterVerified", true)
            metadata.Add("AuthenticatedSender", evidence.Sender)
            metadata.Add("AuthenticatedFromDomain", evidence.FromDomain)
            metadata.Add("AuthenticatedDkimDomain", evidence.DkimDomain)
            metadata.Add("Status", "Pending")
            try
                let! _ = reports.AddEntityAsync(metadata, cancellationToken)
                ()
            with :? RequestFailedException as ex when ex.Status = 409 -> ()
            let! current = reports.GetEntityAsync<TableEntity>(reportKey, "report", cancellationToken = cancellationToken)
            let existing = current.Value
            if existing.GetString("ContentHash") <> report.ContentHash then
                invalidOp "Conflicting reports share the same report identity; operator review is required."
            if existing.GetString("Status") <> "Complete" then
                let nextIndex = existing.GetInt32("NextRecordIndex").GetValueOrDefault()
                if nextIndex < 0 || nextIndex > report.Records.Length then
                    invalidOp "Report processing checkpoint is invalid."
                for index, record in report.Records |> List.indexed |> List.skip nextIndex do
                    cancellationToken.ThrowIfCancellationRequested()
                    let entity = TableEntity(reportKey, index.ToString("D8"))
                    entity.Add("SourceIp", record.SourceIp)
                    entity.Add("Count", record.Count)
                    entity.Add("Disposition", record.Disposition)
                    entity.Add("DkimAlignment", record.DkimAlignment)
                    entity.Add("SpfAlignment", record.SpfAlignment)
                    entity.Add("HeaderFrom", record.HeaderFrom)
                    entity.Add("PolicyEvaluatedXml", record.PolicyEvaluatedXml)
                    entity.Add("AuthResultsXml", record.AuthResultsXml)
                    let! _ = records.UpsertEntityAsync(entity, TableUpdateMode.Replace, cancellationToken)
                    ()
                    if (index + 1) % 10 = 0 then
                        let checkpoint = TableEntity(reportKey, "report")
                        checkpoint.Add("NextRecordIndex", index + 1)
                        let! _ = reports.UpdateEntityAsync(checkpoint, ETag.All, TableUpdateMode.Merge, cancellationToken)
                        ()
                let complete = TableEntity(reportKey, "report")
                complete.Add("Status", "Complete")
                complete.Add("NextRecordIndex", report.Records.Length)
                let! _ = reports.UpdateEntityAsync(complete, ETag.All, TableUpdateMode.Merge, cancellationToken)
                ()
        }
