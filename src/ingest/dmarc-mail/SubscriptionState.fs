namespace DmarcMail

open System
open System.Threading
open Azure
open Azure.Data.Tables
open Azure.Identity

module SubscriptionState =
    let required name =
        match Environment.GetEnvironmentVariable(name) with
        | null | "" -> invalidOp $"Missing required setting {name}."
        | value when String.IsNullOrWhiteSpace(value) -> invalidOp $"Missing required setting {name}."
        | value -> value

    let guid name =
        match Guid.TryParse(required name) with
        | true, value when value <> Guid.Empty -> value
        | _ -> invalidOp $"Setting {name} must be a non-empty GUID."

    let private client () =
        let connection = Environment.GetEnvironmentVariable("TableConnectionString")
        let endpoint = Environment.GetEnvironmentVariable("TableServiceUri")
        let service =
            match String.IsNullOrWhiteSpace(connection), String.IsNullOrWhiteSpace(endpoint) with
            | false, true -> TableServiceClient(connection)
            | true, false ->
                let uri = Uri(endpoint, UriKind.Absolute)
                if uri.Scheme <> Uri.UriSchemeHttps then
                    invalidOp "TableServiceUri must use HTTPS."
                TableServiceClient(uri, DefaultAzureCredential())
            | _ -> invalidOp "Configure exactly one of TableConnectionString or TableServiceUri."
        service.GetTableClient(required "GraphStateTableName")

    let table = lazy (client ())
    let partition () =
        let tenant = guid "GraphTenantId"
        let mailbox = guid "GraphMailboxId"
        $"{tenant:D}-{mailbox:D}"

    let load cancellationToken =
        table.Value.GetEntityIfExistsAsync<TableEntity>(partition (), "subscription", cancellationToken = cancellationToken)

    let initialize cancellationToken =
        task {
            let! result = load cancellationToken
            if result.HasValue then
                return result.Value
            else
                let state = TableEntity(partition (), "subscription")
                state.Add("SubscriptionId", "")
                state.Add("DeltaUrl", "")
                state.Add("NotificationUrl", "")
                state.Add("Expiration", "")
                state.Add("BaselineComplete", false)
                try
                    let! _ = table.Value.AddEntityAsync(state, cancellationToken)
                    ()
                with :? RequestFailedException as ex when ex.Status = 409 ->
                    ()
                let! existing = table.Value.GetEntityAsync<TableEntity>(partition (), "subscription", cancellationToken = cancellationToken)
                return existing.Value
        }

    let save (state: TableEntity) cancellationToken =
        table.Value.UpdateEntityAsync(state, state.ETag, TableUpdateMode.Replace, cancellationToken)

    let addLifecycle subscriptionId lifecycleEvent cancellationToken =
        let item = TableEntity(partition (), "event-" + Guid.NewGuid().ToString("N"))
        item.Add("SubscriptionId", subscriptionId)
        item.Add("LifecycleEvent", lifecycleEvent)
        table.Value.AddEntityAsync(item, cancellationToken)
