namespace DmarcProcessor

open System
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open Azure.Core
open Azure.Identity

module Domain =
    type Source =
        { TenantId: Guid
          MailboxId: Guid
          MessageId: string }

    type Record =
        { SourceIp: string
          Count: int64
          Disposition: string
          DkimAlignment: string
          SpfAlignment: string
          HeaderFrom: string
          PolicyEvaluatedXml: string
          AuthResultsXml: string }

    type Report =
        { Organization: string
          ReporterEmail: string
          ReportId: string
          Domain: string
          PeriodBegin: DateTimeOffset
          PeriodEnd: DateTimeOffset
          ContentHash: string
          Records: Record list }

    let required name =
        match Environment.GetEnvironmentVariable(name) with
        | null | "" -> invalidOp $"Missing required setting {name}."
        | value when String.IsNullOrWhiteSpace(value) -> invalidOp $"Missing required setting {name}."
        | value -> value

    let guidSetting name =
        match Guid.TryParse(required name) with
        | true, id when id <> Guid.Empty -> id
        | _ -> invalidOp $"Setting {name} must be a non-empty GUID."

    let sha256 (value: byte array) =
        SHA256.HashData(value) |> Convert.ToHexString |> fun text -> text.ToLowerInvariant()

    let hashString (value: string) = sha256 (Encoding.UTF8.GetBytes(value))

    let private requiredProperty (name: string) (element: JsonElement) =
        let mutable value = Unchecked.defaultof<JsonElement>
        if element.ValueKind <> JsonValueKind.Object || not (element.TryGetProperty(name, &value)) then
            invalidArg "message" $"Queue message is missing {name}."
        value

    let private text name element =
        let value = requiredProperty name element
        if value.ValueKind <> JsonValueKind.String || String.IsNullOrWhiteSpace(value.GetString()) then
            invalidArg "message" $"Queue message contains invalid {name}."
        value.GetString()

    let private guid name element =
        match Guid.TryParse(text name element) with
        | true, id when id <> Guid.Empty -> id
        | _ -> invalidArg "message" $"Queue message contains invalid {name}."

    let parseEnvelope (json: string) =
        if String.IsNullOrWhiteSpace(json) || json.Length > 8192 then
            invalidArg "message" "Queue message is empty or too large."
        use document =
            try JsonDocument.Parse(json)
            with :? JsonException -> invalidArg "message" "Malformed queue message."
        let root = document.RootElement
        if text "messageType" root <> "dmarc.mail.received" then
            invalidArg "message" "Unsupported message type."
        let version = requiredProperty "schemaVersion" root
        let mutable number = 0
        if version.ValueKind <> JsonValueKind.Number || not (version.TryGetInt32(&number)) || number <> 1 then
            invalidArg "message" "Unsupported message schema version."
        let source = requiredProperty "source" root
        let tenantId = guid "tenantId" source
        let mailboxId = guid "mailboxId" source
        let messageId = text "messageId" source
        if tenantId <> guidSetting "GraphTenantId" || mailboxId <> guidSetting "GraphMailboxId" then
            invalidArg "message" "Queue message references an unexpected tenant or mailbox."
        if messageId.Length > 1024 || not (Regex.IsMatch(messageId, @"^[A-Za-z0-9_+=/-]+$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1.0))) then
            invalidArg "message" "Queue message contains an invalid message ID."
        let identity = String.concat "\n" [ tenantId.ToString("D"); mailboxId.ToString("D"); messageId ]
        if text "eventId" root <> hashString identity then
            invalidArg "message" "Queue message has an invalid event ID."
        { TenantId = tenantId; MailboxId = mailboxId; MessageId = messageId }

    let graphCredential () : TokenCredential =
        match Environment.GetEnvironmentVariable("GraphCredential") with
        | null | "" | "managedidentity" -> ManagedIdentityCredential(ManagedIdentityCredentialOptions())
        | "azurecli" -> AzureCliCredential()
        | _ -> invalidOp "GraphCredential must be managedidentity or azurecli."
