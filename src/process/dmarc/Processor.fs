namespace DmarcProcessor

open System
open System.IO
open System.Net.Http
open System.Net.Http.Headers
open System.Threading
open Azure.Core
open Azure.Identity
open Microsoft.Azure.Functions.Worker
open Microsoft.Extensions.Logging
open Microsoft.Graph
open Microsoft.Graph.Models

module private Graph =
    let credential = lazy (DefaultAzureCredential())
    let client = lazy (new GraphServiceClient(credential.Value))
    let http = new HttpClient(new HttpClientHandler(AllowAutoRedirect = false), Timeout = Timeout.InfiniteTimeSpan)

    let getMessage (source: Domain.Source) (cancellationToken: CancellationToken) =
        client.Value.Users.[source.MailboxId.ToString("D")].Messages.[source.MessageId].GetAsync(
            (fun config -> config.QueryParameters.Select <- [| "receivedDateTime" |]),
            cancellationToken)

    let getAttachments (source: Domain.Source) (cancellationToken: CancellationToken) =
        client.Value.Users.[source.MailboxId.ToString("D")].Messages.[source.MessageId].Attachments.GetAsync(
            (fun config ->
                config.QueryParameters.Select <- [| "id"; "name"; "size"; "isInline" |]
                config.QueryParameters.Top <- Nullable 25),
            cancellationToken)

    let download (source: Domain.Source) (attachmentId: string) (cancellationToken: CancellationToken) =
        task {
            let! token = credential.Value.GetTokenAsync(
                            TokenRequestContext([| "https://graph.microsoft.com/.default" |]),
                            cancellationToken).AsTask()
            let mailbox = source.MailboxId.ToString("D")
            let messageId = Uri.EscapeDataString(source.MessageId)
            let attachmentId = Uri.EscapeDataString(attachmentId)
            let uri = $"https://graph.microsoft.com/v1.0/users/{mailbox}/messages/{messageId}/attachments/{attachmentId}/$value"
            use request = new HttpRequestMessage(HttpMethod.Get, uri)
            request.Headers.Authorization <- AuthenticationHeaderValue("Bearer", token.Token)
            use! response = http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            response.EnsureSuccessStatusCode() |> ignore
            if response.Content.Headers.ContentLength.HasValue
               && response.Content.Headers.ContentLength.Value > int64 Report.maxCompressedBytes then
                raise (InvalidDataException("Attachment exceeds the compressed size limit."))
            use! stream = response.Content.ReadAsStreamAsync(cancellationToken)
            use output = new MemoryStream()
            let buffer = Array.zeroCreate<byte> 8192
            let mutable reading = true
            while reading do
                let! count = stream.ReadAsync(buffer.AsMemory(), cancellationToken)
                if count = 0 then reading <- false
                else
                    if output.Length + int64 count > int64 Report.maxCompressedBytes then
                        raise (InvalidDataException("Attachment exceeds the compressed size limit."))
                    output.Write(buffer, 0, count)
            return output.ToArray()
        }

type Processor(logger: ILogger<Processor>) =
    [<Function("ProcessDmarcMail")>]
    member _.Run(
        [<QueueTrigger("%IngestionQueueName%", Connection = "IngestionQueueConnection")>] message: string,
        context: FunctionContext) =
        task {
            if not (String.Equals(Environment.GetEnvironmentVariable("AllowUnverifiedReporters"), "true", StringComparison.OrdinalIgnoreCase)) then
                invalidOp "Reporter verification is not implemented. Processing is disabled unless AllowUnverifiedReporters is explicitly true."
            let source = Domain.parseEnvelope message
            let policyDomain = Domain.required "DmarcPolicyDomain"
            use timeout = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken)
            timeout.CancelAfter(TimeSpan.FromMinutes(2.0))
            let! mail = Graph.getMessage source timeout.Token
            if isNull mail || not mail.ReceivedDateTime.HasValue then
                invalidOp "Graph returned a message without a receipt time."
            let! attachments = Graph.getAttachments source timeout.Token
            if isNull attachments || isNull attachments.Value || not (String.IsNullOrEmpty(attachments.OdataNextLink)) then
                invalidOp "Graph returned an invalid or oversized attachment list."
            let files =
                attachments.Value
                |> Seq.filter (fun attachment -> not (attachment.IsInline.HasValue && attachment.IsInline.Value))
                |> Seq.toList
            if files.IsEmpty || files.Length > 10 then
                invalidOp "Message must contain between one and ten non-inline attachments."
            for attachment in files do
                match attachment with
                | :? FileAttachment as file when not (String.IsNullOrWhiteSpace(file.Id)) && not (String.IsNullOrWhiteSpace(file.Name)) ->
                    if file.Size.HasValue && (file.Size.Value <= 0 || file.Size.Value > Report.maxCompressedBytes) then
                        raise (InvalidDataException("Attachment exceeds the compressed size limit or is empty."))
                    let! bytes = Graph.download source file.Id timeout.Token
                    let report = Report.parse policyDomain file.Name bytes timeout.Token
                    do! Storage.save report mail.ReceivedDateTime.Value timeout.Token
                | _ -> raise (InvalidDataException("Unsupported or incomplete message attachment."))
            logger.LogWarning("Processed DMARC report attachments with reporter verification disabled.")
        }
