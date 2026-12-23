namespace DmarcMail

open System
open System.Net
open System.Net.Http
open System.Net.Http.Headers
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open System.Threading
open Azure
open Azure.Core
open Azure.Data.Tables
open Azure.Identity
open Microsoft.Azure.Functions.Worker
open Microsoft.Extensions.Logging

module private Maintenance =
    let credential = lazy (DefaultAzureCredential())
    let http = new HttpClient(new HttpClientHandler(AllowAutoRedirect = false), Timeout = TimeSpan.FromSeconds(60.0))

    let endpoint () =
        let uri = Uri(SubscriptionState.required "GraphNotificationUrl", UriKind.Absolute)
        if uri.Scheme <> Uri.UriSchemeHttps || not (String.IsNullOrEmpty(uri.Query))
           || not (String.IsNullOrEmpty(uri.Fragment)) || not (String.IsNullOrEmpty(uri.UserInfo))
           || not (uri.AbsolutePath.EndsWith("/api/graph/mail", StringComparison.OrdinalIgnoreCase)) then
            invalidOp "GraphNotificationUrl must be the public HTTPS URL ending in /api/graph/mail, without a query."
        uri.AbsoluteUri

    let graphUri (value: string) =
        let uri = Uri(value, UriKind.Absolute)
        if uri.Scheme <> Uri.UriSchemeHttps || uri.Host <> "graph.microsoft.com" || not uri.IsDefaultPort
           || not (String.IsNullOrEmpty(uri.UserInfo)) || not (uri.AbsolutePath.StartsWith("/v1.0/", StringComparison.Ordinal)) then
            invalidOp "Graph returned an invalid continuation URL."
        uri

    let request methodName url (body: string option) cancellationToken =
        task {
            let uri = graphUri url
            let! token = credential.Value.GetTokenAsync(TokenRequestContext([| "https://graph.microsoft.com/.default" |]), cancellationToken).AsTask()
            use request = new HttpRequestMessage(methodName, uri)
            request.Headers.Authorization <- AuthenticationHeaderValue("Bearer", token.Token)
            match body with
            | Some json -> request.Content <- new StringContent(json, Encoding.UTF8, "application/json")
            | None -> ()
            use! response = http.SendAsync(request, cancellationToken)
            let! content = response.Content.ReadAsStringAsync(cancellationToken)
            if not response.IsSuccessStatusCode then
                raise (HttpRequestException($"Graph request failed with HTTP {int response.StatusCode}.", null, Nullable response.StatusCode))
            return content
        }

    let jsonProperty name (element: JsonElement) = Notifications.stringProperty name element

    let requiredProperty name element =
        match jsonProperty name element with
        | Some value -> value
        | None -> invalidOp $"Graph response is missing {name}."

    let validDeltaUrl (mailbox: string) value =
        let uri = graphUri value
        if not (uri.AbsolutePath.Contains(mailbox, StringComparison.OrdinalIgnoreCase))
           || not (uri.AbsolutePath.Contains("/mailFolders", StringComparison.OrdinalIgnoreCase))
           || not (uri.AbsolutePath.Contains("/messages/delta", StringComparison.OrdinalIgnoreCase)) then
            invalidOp "Graph returned a delta URL outside the configured mailbox."
        uri.AbsoluteUri

    let resource () =
        let mailbox = SubscriptionState.guid "GraphMailboxId"
        $"/users/{mailbox:D}/mailFolders/inbox/messages"
    let expiration () = DateTimeOffset.UtcNow.AddDays(6.0).ToString("O")

    let createSubscription notificationUrl cancellationToken =
        task {
            Notifications.settings Guid.Empty |> ignore
            let payload =
                JsonSerializer.Serialize(
                    {| changeType = "created"
                       notificationUrl = notificationUrl
                       lifecycleNotificationUrl = notificationUrl
                       resource = resource ()
                       expirationDateTime = expiration ()
                       clientState = SubscriptionState.required "GraphClientState" |})
            let! response = request HttpMethod.Post "https://graph.microsoft.com/v1.0/subscriptions" (Some payload) cancellationToken
            use doc = JsonDocument.Parse(response)
            return requiredProperty "id" doc.RootElement, requiredProperty "expirationDateTime" doc.RootElement
        }

    let findSubscription notificationUrl cancellationToken =
        task {
            let mutable next = Some "https://graph.microsoft.com/v1.0/subscriptions"
            let matches = ResizeArray<string * string>()
            while next.IsSome do
                let! response = request HttpMethod.Get next.Value None cancellationToken
                use doc = JsonDocument.Parse(response)
                match Notifications.property "value" doc.RootElement with
                | Some items when items.ValueKind = JsonValueKind.Array ->
                    for item in items.EnumerateArray() do
                        let matchesText property (expected: string) =
                            match jsonProperty property item with
                            | Some value -> String.Equals(value.TrimStart('/'), expected.TrimStart('/'), StringComparison.OrdinalIgnoreCase)
                            | None -> false
                        if matchesText "resource" (resource ()) && matchesText "notificationUrl" notificationUrl
                           && matchesText "lifecycleNotificationUrl" notificationUrl && matchesText "changeType" "created" then
                            matches.Add(requiredProperty "id" item, requiredProperty "expirationDateTime" item)
                | _ -> invalidOp "Graph returned an invalid subscription list."
                next <- jsonProperty "@odata.nextLink" doc.RootElement
            if matches.Count > 1 then
                invalidOp "Multiple matching Graph subscriptions require operator review."
            return if matches.Count = 1 then Some matches.[0] else None
        }

    let saveState (state: TableEntity) cancellationToken =
        task {
            let! _ = SubscriptionState.save state cancellationToken
            let! refreshed = SubscriptionState.load cancellationToken
            if not refreshed.HasValue then invalidOp "Graph subscription state disappeared."
            return refreshed.Value
        }

    let ensureSubscription (state: TableEntity) removed cancellationToken =
        task {
            let! state =
                if String.IsNullOrWhiteSpace(state.GetString("NotificationUrl")) then
                    state.["NotificationUrl"] <- endpoint () + "?instanceId=" + Guid.NewGuid().ToString("N")
                    saveState state cancellationToken
                else task { return state }
            let id = state.GetString("SubscriptionId")
            let notificationUrl = state.GetString("NotificationUrl")
            if String.IsNullOrWhiteSpace(id) || removed then
                let! existing = findSubscription notificationUrl cancellationToken
                let! subscription =
                    match existing with
                    | Some (existingId, _) when removed && String.Equals(existingId, id, StringComparison.OrdinalIgnoreCase) ->
                        invalidOp "The removed Graph subscription is still present; retrying before creating its replacement."
                    | Some value -> task { return value }
                    | None -> createSubscription notificationUrl cancellationToken
                let newId, expires = subscription
                match Guid.TryParse(newId) with
                | true, parsed when parsed <> Guid.Empty -> state.["SubscriptionId"] <- parsed.ToString("D")
                | _ -> invalidOp "Graph returned an invalid subscription ID."
                state.["Expiration"] <- expires
                return! saveState state cancellationToken
            else
                return state
        }

    let renew (state: TableEntity) cancellationToken =
        task {
            let id = state.GetString("SubscriptionId")
            let json = JsonSerializer.Serialize({| expirationDateTime = expiration () |})
            let! response = request HttpMethod.Patch $"https://graph.microsoft.com/v1.0/subscriptions/{id}" (Some json) cancellationToken
            use doc = JsonDocument.Parse(response)
            state.["Expiration"] <- requiredProperty "expirationDateTime" doc.RootElement
            return! saveState state cancellationToken
        }

    let sync (state: TableEntity) (logger: ILogger) cancellationToken =
        task {
            let mailbox = (SubscriptionState.guid "GraphMailboxId").ToString("D")
            let id = Guid.Parse(state.GetString("SubscriptionId"))
            let config = Notifications.settings id
            let mutable currentState = state
            let mutable next = state.GetString("DeltaUrl")
            if String.IsNullOrEmpty(next) then
                next <- $"https://graph.microsoft.com/v1.0/users/{mailbox}/mailFolders/inbox/messages/delta?changeType=created"
            let mutable complete = false
            while not complete do
                let! response =
                    task {
                        try
                            let! content = request HttpMethod.Get (validDeltaUrl mailbox next) None cancellationToken
                            return Some content
                        with :? HttpRequestException as ex when ex.StatusCode = Nullable HttpStatusCode.Gone ->
                            logger.LogError("Graph rejected the Inbox delta checkpoint; restarting the baseline may miss messages.")
                            currentState.["DeltaUrl"] <- ""
                            currentState.["BaselineComplete"] <- false
                            let! _ = saveState currentState cancellationToken
                            return None
                    }
                if response.IsNone then
                    invalidOp "Graph Inbox delta checkpoint expired; baseline will restart on the next timer run."
                use doc = JsonDocument.Parse(response.Value)
                match Notifications.property "value" doc.RootElement with
                | Some items when items.ValueKind = JsonValueKind.Array ->
                    if currentState.GetBoolean("BaselineComplete").GetValueOrDefault() then
                        for item in items.EnumerateArray() do
                            if (Notifications.property "@removed" item).IsNone then
                                let messageId = requiredProperty "id" item
                                if messageId.Length > 1024 || not (Regex.IsMatch(messageId, @"^[A-Za-z0-9_+=/-]+$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1.0))) then
                                    invalidOp "Graph returned an invalid message ID."
                                let message = JsonSerializer.Serialize(Notifications.envelope config messageId)
                                let! _ = Notifications.queueClient.Value.SendMessageAsync(message, cancellationToken = cancellationToken)
                                ()
                | _ -> invalidOp "Graph returned an invalid delta page."
                match jsonProperty "@odata.nextLink" doc.RootElement, jsonProperty "@odata.deltaLink" doc.RootElement with
                | Some url, None -> next <- validDeltaUrl mailbox url
                | None, Some url ->
                    next <- validDeltaUrl mailbox url
                    currentState.["BaselineComplete"] <- true
                    complete <- true
                | _ -> invalidOp "Graph delta page has an invalid continuation."
                currentState.["DeltaUrl"] <- next
                let! saved = saveState currentState cancellationToken
                currentState <- saved
            return currentState
        }

type SubscriptionMaintenance(logger: ILogger<SubscriptionMaintenance>) =
    [<Function("GraphSubscriptionMaintenance")>]
    member _.Run([<TimerTrigger("0 */5 * * * *")>] _timer: TimerInfo, context: FunctionContext) =
        task {
            let cancellationToken = context.CancellationToken
            let! initial = SubscriptionState.initialize cancellationToken
            let partition = SubscriptionState.partition ()
            let events =
                SubscriptionState.table.Value.Query<TableEntity>($"PartitionKey eq '{partition}'")
                |> Seq.filter (fun item -> item.RowKey.StartsWith("event-", StringComparison.Ordinal))
                |> Seq.toList
            let currentId = initial.GetString("SubscriptionId")
            let relevant = events |> List.filter (fun item -> item.GetString("SubscriptionId") = currentId)
            let expired =
                match DateTimeOffset.TryParse(initial.GetString("Expiration")) with
                | true, value -> value <= DateTimeOffset.UtcNow
                | _ -> false
            let removed = expired || (relevant |> List.exists (fun item -> item.GetString("LifecycleEvent") = "subscriptionRemoved"))
            let! state = Maintenance.ensureSubscription initial removed cancellationToken
            let reauthorize = relevant |> List.exists (fun item -> item.GetString("LifecycleEvent") = "reauthorizationRequired")
            let expires =
                match DateTimeOffset.TryParse(state.GetString("Expiration")) with
                | true, value -> value
                | _ -> DateTimeOffset.MinValue
            let! state =
                task {
                    if reauthorize || expires <= DateTimeOffset.UtcNow.AddDays(1.0) then
                        try
                            return! Maintenance.renew state cancellationToken
                        with :? HttpRequestException as ex when ex.StatusCode = Nullable HttpStatusCode.NotFound ->
                            return! Maintenance.ensureSubscription state true cancellationToken
                    else
                        return state
                }
            let! _ = Maintenance.sync state logger cancellationToken
            for item in events do
                let! _ = SubscriptionState.table.Value.DeleteEntityAsync(item.PartitionKey, item.RowKey, item.ETag, cancellationToken)
                ()
            if removed then logger.LogWarning("A removed Graph subscription was recreated and Inbox synchronization completed.")
        }
