namespace DmarcReporting

open System
open System.Collections.Generic
open System.Globalization
open System.Net
open System.Runtime.CompilerServices
open System.Text.Json
open System.Threading
open Azure.Data.Tables
open DmarcProcessor
open Microsoft.Azure.Functions.Worker
open Microsoft.Azure.Functions.Worker.Http

module DailyReport =
    type Row =
        { date: string
          mutable reportCount: int
          mutable multiDayReportCount: int
          mutable totalMessages: int64
          mutable dispositionNone: int64
          mutable dispositionQuarantine: int64
          mutable dispositionReject: int64
          mutable dkimAlignedPass: int64
          mutable dkimAlignedFail: int64
          mutable spfAlignedPass: int64
          mutable spfAlignedFail: int64 }

    let private empty date =
        { date = date; reportCount = 0; multiDayReportCount = 0
          totalMessages = 0L; dispositionNone = 0L; dispositionQuarantine = 0L; dispositionReject = 0L
          dkimAlignedPass = 0L; dkimAlignedFail = 0L; spfAlignedPass = 0L; spfAlignedFail = 0L }

    let private addRecord (row: Row) (record: TableEntity) =
        let value = record.GetInt64("Count")
        if not value.HasValue || value.Value < 0L then invalidOp "Stored DMARC record has an invalid count."
        let count = value.Value
        row.totalMessages <- Checked.(+) row.totalMessages count
        match record.GetString("Disposition") with
        | "none" -> row.dispositionNone <- Checked.(+) row.dispositionNone count
        | "quarantine" -> row.dispositionQuarantine <- Checked.(+) row.dispositionQuarantine count
        | "reject" -> row.dispositionReject <- Checked.(+) row.dispositionReject count
        | _ -> invalidOp "Stored DMARC record has an invalid disposition."
        match record.GetString("DkimAlignment") with
        | "pass" -> row.dkimAlignedPass <- Checked.(+) row.dkimAlignedPass count
        | "fail" -> row.dkimAlignedFail <- Checked.(+) row.dkimAlignedFail count
        | _ -> invalidOp "Stored DMARC record has an invalid DKIM alignment."
        match record.GetString("SpfAlignment") with
        | "pass" -> row.spfAlignedPass <- Checked.(+) row.spfAlignedPass count
        | "fail" -> row.spfAlignedFail <- Checked.(+) row.spfAlignedFail count
        | _ -> invalidOp "Stored DMARC record has an invalid SPF alignment."

    let private readRecords (records: TableClient) (report: TableEntity) (row: Row) (cancellationToken: CancellationToken) =
        task {
            let filter = TableClient.CreateQueryFilter(FormattableStringFactory.Create("PartitionKey eq {0}", report.PartitionKey))
            use iterator = records.QueryAsync<TableEntity>(filter, cancellationToken = cancellationToken).GetAsyncEnumerator(cancellationToken)
            let mutable count = 0
            let mutable reading = true
            while reading do
                let! next = iterator.MoveNextAsync().AsTask()
                if next then
                    addRecord row iterator.Current
                    count <- count + 1
                else reading <- false
            let expected = report.GetInt32("RecordCount")
            if not expected.HasValue || expected.Value <> count then
                invalidOp "A complete DMARC report has missing or unexpected records."
        }

    let read days (today: DateTime) (cancellationToken: CancellationToken) =
        task {
            let first = today.AddDays(float (1 - days))
            let lastExclusive = today.AddDays(1.0)
            let rows = Array.init days (fun index -> empty (first.AddDays(float index).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)))
            let reports, records = Storage.getTableClients ()
            let startTime = DateTimeOffset(first, TimeSpan.Zero)
            let endTime = DateTimeOffset(lastExclusive, TimeSpan.Zero)
            let status = "Complete"
            let filter = TableClient.CreateQueryFilter(FormattableStringFactory.Create("Status eq {0} and PeriodBegin ge {1} and PeriodBegin lt {2}", status, startTime, endTime))
            use iterator = reports.QueryAsync<TableEntity>(filter, cancellationToken = cancellationToken).GetAsyncEnumerator(cancellationToken)
            let mutable reading = true
            while reading do
                let! next = iterator.MoveNextAsync().AsTask()
                if next then
                    let report = iterator.Current
                    let beginTime = report.GetDateTimeOffset("PeriodBegin")
                    let endTime = report.GetDateTimeOffset("PeriodEnd")
                    if not beginTime.HasValue || not endTime.HasValue || endTime.Value < beginTime.Value then
                        invalidOp "Stored DMARC report has an invalid reporting interval."
                    let startDate = beginTime.Value.UtcDateTime.Date
                    let index = int (startDate - first).TotalDays
                    if index < 0 || index >= rows.Length then
                        invalidOp "Stored DMARC report falls outside the requested interval."
                    let row = rows.[index]
                    do! readRecords records report row cancellationToken
                    row.reportCount <- row.reportCount + 1
                    if endTime.Value.UtcDateTime.Date > startDate then
                        row.multiDayReportCount <- row.multiDayReportCount + 1
                else reading <- false
            return rows
        }

type DailyReportEndpoint() =
    [<Function("DmarcDailyReport")>]
    member _.Run([<HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "dmarc/daily")>] request: HttpRequestData, context: FunctionContext) =
        task {
            let! authorization = ReportingAuth.authorize request context.CancellationToken
            if authorization <> 200 then
                let response = request.CreateResponse(enum<HttpStatusCode> authorization)
                if authorization = 401 then response.Headers.Add("WWW-Authenticate", ReportingAuth.challenge ())
                return response
            else
                let values = request.Query.GetValues("days")
                let mutable days = 0
                if request.Query.Count <> 1 || isNull values || values.Length <> 1
                   || not (Int32.TryParse(values.[0], NumberStyles.None, CultureInfo.InvariantCulture, &days))
                   || days < 1 || days > 180 then
                    let response = request.CreateResponse(HttpStatusCode.BadRequest)
                    do! response.WriteStringAsync("Specify days as an integer from 1 to 180.")
                    return response
                else
                    let! rows = DailyReport.read days DateTime.UtcNow.Date context.CancellationToken
                    let response = request.CreateResponse(HttpStatusCode.OK)
                    response.Headers.Add("Content-Type", "application/json; charset=utf-8")
                    response.Headers.Add("Cache-Control", "no-store")
                    do! response.WriteStringAsync(JsonSerializer.Serialize(rows))
                    return response
        }
