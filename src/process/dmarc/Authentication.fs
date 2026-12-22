namespace DmarcProcessor

open System
open System.IO
open System.Net.Mail
open System.Text.Json
open System.Text.RegularExpressions
open Microsoft.Graph.Models

module Authentication =
    type Evidence =
        { Sender: string
          FromDomain: string
          DkimDomain: string }

    let private comparison = StringComparison.OrdinalIgnoreCase
    let private matches left right = String.Equals(left, right, comparison)
    let private regex pattern value =
        Regex.Match(value, pattern, RegexOptions.IgnoreCase ||| RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1.0))

    let private property (name: string) (element: JsonElement) =
        let mutable value = Unchecked.defaultof<JsonElement>
        if element.ValueKind <> JsonValueKind.Object || not (element.TryGetProperty(name, &value))
           || value.ValueKind <> JsonValueKind.String || String.IsNullOrWhiteSpace(value.GetString()) then
            invalidOp $"Reporter settings contain an invalid {name}."
        value.GetString()

    let private readSettings () =
        let path = Path.Combine(AppContext.BaseDirectory, "reporter-settings.json")
        use document = JsonDocument.Parse(File.ReadAllText(path))
        let mutable verified = Unchecked.defaultof<JsonElement>
        if document.RootElement.ValueKind <> JsonValueKind.Object
           || not (document.RootElement.TryGetProperty("mailFlowVerified", &verified))
           || verified.ValueKind <> JsonValueKind.True then
            invalidOp "Reporter verification is disabled until the Microsoft 365 mail-flow boundary has been verified."
        let mutable reporters = Unchecked.defaultof<JsonElement>
        if document.RootElement.ValueKind <> JsonValueKind.Object
           || not (document.RootElement.TryGetProperty("reporters", &reporters))
           || reporters.ValueKind <> JsonValueKind.Array then
            invalidOp "Reporter settings must contain a reporters array."
        let settings =
            reporters.EnumerateArray()
            |> Seq.map (fun entry ->
                let sender = property "sender" entry
                let fromDomain = property "fromDomain" entry
                let dkimDomain = property "dkimDomain" entry
                let mutable address = Unchecked.defaultof<MailAddress>
                if not (MailAddress.TryCreate(sender, &address))
                   || not (matches sender address.Address)
                   || not (matches address.Host fromDomain)
                   || Uri.CheckHostName(fromDomain) <> UriHostNameType.Dns
                   || Uri.CheckHostName(dkimDomain) <> UriHostNameType.Dns then
                    invalidOp "Reporter settings contain an invalid sender or domain."
                { Sender = sender; FromDomain = fromDomain; DkimDomain = dkimDomain })
            |> Seq.toList
        if settings.IsEmpty || (settings |> List.map (fun entry -> entry.Sender.ToLowerInvariant()) |> List.distinct |> List.length) <> settings.Length then
            invalidOp "Reporter settings must contain distinct approved senders."
        settings

    let private settings = lazy (readSettings ())

    let verify (mail: Message) =
        if isNull mail || isNull mail.InternetMessageHeaders || isNull mail.From
           || isNull mail.From.EmailAddress || String.IsNullOrWhiteSpace(mail.From.EmailAddress.Address) then
            invalidOp "Message is missing sender authentication information."
        let headers name =
            mail.InternetMessageHeaders
            |> Seq.filter (fun header -> not (isNull header) && matches header.Name name)
            |> Seq.map (fun header -> header.Value)
            |> Seq.toList
        let single name =
            match headers name with
            | [ value ] when not (String.IsNullOrWhiteSpace(value)) -> value
            | _ -> invalidOp $"Message has missing or ambiguous {name} headers."
        let from = single "From"
        let mutable fromAddress = Unchecked.defaultof<MailAddress>
        if not (MailAddress.TryCreate(from, &fromAddress))
           || not (matches fromAddress.Address mail.From.EmailAddress.Address) then
            invalidOp "Message sender does not match its From header."
        let reporter =
            settings.Value
            |> List.tryFind (fun entry -> matches entry.Sender fromAddress.Address)
            |> Option.defaultWith (fun () -> invalidOp "Message sender is not an approved reporter.")
        let result = single "Authentication-Results"
        let parts = result.Split(';') |> Array.map (fun part -> part.Trim())
        if parts.Length < 2 || not ((regex @"^mx\.microsoft\.com(?:\s+1)?$" parts.[0]).Success) then
            invalidOp "Message does not contain an expected Microsoft 365 authentication result."
        let methodResult name =
            let candidates =
                parts
                |> Array.skip 1
                |> Array.filter (fun part -> (regex ("^" + name + @"\s*=") part).Success)
            match candidates with
            | [| value |] -> value
            | _ -> invalidOp $"Message has missing or ambiguous {name} results."
        let dmarc =
            regex @"^dmarc\s*=\s*pass\s*(?:\([^()]*\)\s*)?(?:action\s*=\s*[a-z0-9.]+\s+)?header\.from\s*=\s*([a-z0-9.-]+)\s*$" (methodResult "dmarc")
        let dkim =
            regex @"^dkim\s*=\s*pass\s*(?:\([^()]*\)\s*)?header\.d\s*=\s*([a-z0-9.-]+)\s*$" (methodResult "dkim")
        if not dmarc.Success || not (matches dmarc.Groups.[1].Value reporter.FromDomain)
           || not dkim.Success || not (matches dkim.Groups.[1].Value reporter.DkimDomain) then
            invalidOp "Reporter DMARC or DKIM authentication did not match the approved policy."
        reporter
