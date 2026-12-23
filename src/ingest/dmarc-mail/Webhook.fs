namespace DmarcMail

open System
open System.IO
open System.Net
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open Azure
open Azure.Core
open Azure.Identity
open Azure.Storage.Queues
open Azure.Storage.Queues.Models
open Microsoft.Azure.Functions.Worker
open Microsoft.Azure.Functions.Worker.Http
open Microsoft.Extensions.Logging

module Notifications =
    type Settings =
        { TenantId: Guid
          MailboxId: Guid
          SubscriptionId: Guid
          ClientState: string }

    type Source =
        { tenantId: string
          mailboxId: string
          messageId: string }

    type Envelope =
        { messageType: string
          schemaVersion: int
          eventId: string
          source: Source }

    let requiredSetting name =
        match Environment.GetEnvironmentVariable(name) with
        | null | "" -> invalidOp $"Missing required setting {name}."
        | value when String.IsNullOrWhiteSpace(value) -> invalidOp $"Missing required setting {name}."
        | value -> value

    let guidSetting name =
        match Guid.TryParse(requiredSetting name) with
        | true, id when id <> Guid.Empty -> id
        | _ -> invalidOp $"Setting {name} must be a non-empty GUID."

    let settings subscriptionId =
        let state = requiredSetting "GraphClientState"
        if state.Length < 32 || state.Length > 128 then
            invalidOp "GraphClientState must contain between 32 and 128 characters."
        { TenantId = guidSetting "GraphTenantId"
          MailboxId = guidSetting "GraphMailboxId"
          SubscriptionId = subscriptionId
          ClientState = state }

    let property (name: string) (element: JsonElement) =
        let mutable value = Unchecked.defaultof<JsonElement>
        if element.ValueKind = JsonValueKind.Object && element.TryGetProperty(name, &value) then
            Some value
        else
            None

    let stringProperty name element =
        match property name element with
        | Some value when value.ValueKind = JsonValueKind.String ->
            match value.GetString() with
            | null | "" -> None
            | text -> Some text
        | _ -> None

    let matchesGuid expected value =
        match Guid.TryParse(value: string) with
        | true, parsed -> parsed = expected
        | _ -> false

    let validResource mailboxId messageId resource =
        let patterns =
            [ @"^/?users/(?<mailbox>[0-9a-f-]+)/messages/(?<message>.+)$"
              @"^/?users\('(?<mailbox>[0-9a-f-]+)'\)/messages\('(?<message>.+)'\)$" ]
        patterns
        |> List.exists (fun pattern ->
            let m = Regex.Match(resource, pattern, RegexOptions.IgnoreCase ||| RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1.0))
            m.Success
            && matchesGuid mailboxId m.Groups.["mailbox"].Value
            && String.Equals(messageId, m.Groups.["message"].Value, StringComparison.Ordinal))

    let validIdentity (config: Settings) item =
        match stringProperty "subscriptionId" item, stringProperty "tenantId" item, stringProperty "clientState" item with
        | Some subscription, Some tenant, Some state ->
            matchesGuid config.SubscriptionId subscription
            && matchesGuid config.TenantId tenant
            && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(config.ClientState), Encoding.UTF8.GetBytes(state))
        | _ -> false

    let envelope (config: Settings) id =
        let tenantId = config.TenantId.ToString("D")
        let mailboxId = config.MailboxId.ToString("D")
        let identity = String.concat "\n" [ tenantId; mailboxId; id ]
        let eventId = SHA256.HashData(Encoding.UTF8.GetBytes(identity)) |> Convert.ToHexString |> fun s -> s.ToLowerInvariant()
        { messageType = "dmarc.mail.received"
          schemaVersion = 1
          eventId = eventId
          source = { tenantId = tenantId; mailboxId = mailboxId; messageId = id } }

    let validate (config: Settings) (item: JsonElement) =
        let resourceData = property "resourceData" item
        let messageId = resourceData |> Option.bind (stringProperty "id")
        match stringProperty "subscriptionId" item, stringProperty "tenantId" item,
              stringProperty "clientState" item, stringProperty "changeType" item,
              stringProperty "resource" item, messageId with
        | Some _, Some _, Some _, Some "created", Some resource, Some id
            when validIdentity config item
                 && id.Length <= 1024
                 && Regex.IsMatch(id, @"^[A-Za-z0-9_+=/-]+$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1.0))
                 && validResource config.MailboxId id resource ->
            Some (envelope config id)
        | _ -> None

    let createQueueClient () =
        let queueName = requiredSetting "IngestionQueueName"
        let connection = Environment.GetEnvironmentVariable("IngestionQueueConnection")
        let serviceUri = Environment.GetEnvironmentVariable("IngestionQueueConnection__queueServiceUri")
        let rawCredentialMode = Environment.GetEnvironmentVariable("IngestionQueueConnection__credential")
        let credentialMode = if isNull rawCredentialMode then "" else rawCredentialMode.Trim()
        let clientId = Environment.GetEnvironmentVariable("IngestionQueueConnection__clientId")
        let options = QueueClientOptions(MessageEncoding = QueueMessageEncoding.Base64)
        match String.IsNullOrWhiteSpace(connection), String.IsNullOrWhiteSpace(serviceUri) with
        | false, true -> QueueClient(connection, queueName, options)
        | true, false ->
            let uri = Uri(serviceUri, UriKind.Absolute)
            if uri.Scheme <> Uri.UriSchemeHttps then
                invalidOp "IngestionQueueConnection__queueServiceUri must use HTTPS."
            if uri.AbsolutePath <> "/" || not (String.IsNullOrEmpty(uri.Query)) || not (String.IsNullOrEmpty(uri.Fragment)) then
                invalidOp "IngestionQueueConnection__queueServiceUri must be a queue service endpoint without a path, query, or fragment."
            let credential: TokenCredential =
                match credentialMode, String.IsNullOrWhiteSpace(clientId) with
                | "", true -> DefaultAzureCredential()
                | "", false ->
                    invalidOp "Set IngestionQueueConnection__credential=managedidentity when IngestionQueueConnection__clientId is specified."
                | value, true when String.Equals(value, "managedidentity", StringComparison.OrdinalIgnoreCase) ->
                    ManagedIdentityCredential(ManagedIdentityId.SystemAssigned)
                | value, false when String.Equals(value, "managedidentity", StringComparison.OrdinalIgnoreCase) ->
                    ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(clientId))
                | _ -> invalidOp "IngestionQueueConnection__credential must be managedidentity when specified."
            QueueClient(Uri(uri, queueName), credential, options)
        | _ -> invalidOp "Configure exactly one of IngestionQueueConnection or IngestionQueueConnection__queueServiceUri."

    let queueClient = lazy (createQueueClient ())

type Webhook(logger: ILogger<Webhook>) =
    let maxBodyBytes = 256 * 1024

    [<Function("GraphMailWebhook")>]
    member _.Run([<HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "graph/mail")>] request: HttpRequestData) =
        task {
            let token = request.Query.["validationToken"]
            if not (isNull token) then
                let response = request.CreateResponse(HttpStatusCode.OK)
                response.Headers.Add("Content-Type", "text/plain; charset=utf-8")
                do! response.WriteStringAsync(token)
                return response
            else
                let! state = SubscriptionState.load Threading.CancellationToken.None
                let subscriptionId =
                    if not state.HasValue then
                        logger.LogError("Graph subscription state is not initialized.")
                        invalidOp "Graph subscription state is not initialized."
                    match Guid.TryParse(state.Value.GetString("SubscriptionId")) with
                    | true, id when id <> Guid.Empty -> id
                    | _ -> invalidOp "Graph subscription state has no valid subscription ID."
                let config = Notifications.settings subscriptionId
                use body = new MemoryStream()
                let buffer = Array.zeroCreate<byte> 8192
                let mutable reading = true
                while reading && body.Length <= int64 maxBodyBytes do
                    let! count = request.Body.ReadAsync(buffer.AsMemory())
                    if count = 0 then reading <- false
                    else body.Write(buffer, 0, count)
                if body.Length > int64 maxBodyBytes then
                    logger.LogWarning("Rejected an oversized Graph notification batch.")
                    return request.CreateResponse(HttpStatusCode.RequestEntityTooLarge)
                else
                    let notifications =
                        try
                            use document = JsonDocument.Parse(body.ToArray().AsMemory())
                            match Notifications.property "value" document.RootElement with
                            | Some items when items.ValueKind = JsonValueKind.Array && items.GetArrayLength() > 0 ->
                                items.EnumerateArray()
                                |> Seq.map (fun item ->
                                    match Notifications.stringProperty "lifecycleEvent" item with
                                    | Some lifecycle when Notifications.validIdentity config item
                                                          && List.contains lifecycle [ "reauthorizationRequired"; "subscriptionRemoved"; "missed" ] ->
                                        Some (Choice2Of2 lifecycle)
                                    | Some _ -> None
                                    | None -> Notifications.validate config item |> Option.map Choice1Of2)
                                |> Seq.toList
                                |> Some
                            | _ -> None
                        with :? JsonException -> None
                    match notifications with
                    | None ->
                        logger.LogWarning("Rejected a malformed Graph notification batch.")
                        return request.CreateResponse(HttpStatusCode.BadRequest)
                    | Some items when items |> List.exists Option.isNone ->
                        logger.LogWarning("Rejected a Graph notification batch with invalid notification identity or resource.")
                        return request.CreateResponse(HttpStatusCode.BadRequest)
                    | Some items ->
                        try
                            for item in items do
                                match Option.get item with
                                | Choice1Of2 envelope ->
                                    let message = JsonSerializer.Serialize(envelope)
                                    let! _ = Notifications.queueClient.Value.SendMessageAsync(message)
                                    ()
                                | Choice2Of2 lifecycle ->
                                    let! _ = SubscriptionState.addLifecycle (config.SubscriptionId.ToString("D")) lifecycle Threading.CancellationToken.None
                                    ()
                            return request.CreateResponse(HttpStatusCode.Accepted)
                        with :? RequestFailedException as ex ->
                            logger.LogError("Notification persistence failed with Azure Storage status {Status}.", ex.Status)
                            return request.CreateResponse(HttpStatusCode.ServiceUnavailable)
        }
