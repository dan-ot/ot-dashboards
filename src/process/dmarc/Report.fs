namespace DmarcProcessor

open System
open System.Globalization
open System.IO
open System.IO.Compression
open System.Net
open System.Text
open System.Threading
open System.Xml
open System.Xml.Linq
open DmarcProcessor.Domain

module Report =
    let maxCompressedBytes = 5 * 1024 * 1024
    let maxExpandedBytes = 20 * 1024 * 1024
    let maxRecords = 10000
    let private maxFieldLength = 4096

    let private reject message = raise (InvalidDataException(message))

    let private readBounded (source: Stream) limit (cancellationToken: CancellationToken) =
        use output = new MemoryStream()
        let buffer = Array.zeroCreate<byte> 8192
        let mutable count = source.Read(buffer, 0, buffer.Length)
        while count > 0 do
            cancellationToken.ThrowIfCancellationRequested()
            if output.Length + int64 count > int64 limit then
                reject "Expanded attachment exceeds the configured limit."
            output.Write(buffer, 0, count)
            count <- source.Read(buffer, 0, buffer.Length)
        output.ToArray()

    let private expand (name: string) (content: byte array) cancellationToken =
        if content.Length = 0 || content.Length > maxCompressedBytes then
            reject "Attachment is empty or exceeds the compressed size limit."
        let limit = min maxExpandedBytes (content.Length * 100)
        use input = new MemoryStream(content, false)
        match name with
        | _ when name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ->
            use archive = new ZipArchive(input, ZipArchiveMode.Read)
            if archive.Entries.Count <> 1 then
                reject "A ZIP archive must contain exactly one XML file."
            let entry = archive.Entries.[0]
            if entry.FullName <> entry.Name || not (entry.Name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
               || entry.Name.Contains('\\') || entry.Name = "." || entry.Name = ".." then
                reject "ZIP archive contains an unsafe or unexpected entry."
            if entry.Length > int64 limit then
                reject "ZIP archive exceeds the expanded size or compression ratio limit."
            use stream = entry.Open()
            readBounded stream limit cancellationToken
        | _ when name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ->
            use stream = new GZipStream(input, CompressionMode.Decompress)
            readBounded stream limit cancellationToken
        | _ when name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) ->
            content
        | _ ->
            reject "Unsupported attachment type."

    let private children name (element: XElement) =
        element.Elements() |> Seq.filter (fun child -> child.Name.LocalName = name) |> Seq.toList

    let private one name element =
        match children name element with
        | [ item ] -> item
        | _ -> reject $"Expected exactly one {name} element."

    let private value name element =
        let item = one name element
        if item.HasElements then reject $"Invalid {name} field."
        let text = item.Value.Trim()
        if String.IsNullOrWhiteSpace(text) || text.Length > maxFieldLength then
            reject $"Invalid {name} field."
        text

    let private unixTime name element =
        let mutable seconds = 0L
        if not (Int64.TryParse(value name element, NumberStyles.None, CultureInfo.InvariantCulture, &seconds)) then
            reject $"Invalid {name} timestamp."
        try DateTimeOffset.FromUnixTimeSeconds(seconds)
        with :? ArgumentOutOfRangeException -> reject $"Invalid {name} timestamp."

    let private xmlField (element: XElement) =
        let text = element.ToString(SaveOptions.DisableFormatting)
        if text.Length > 30000 then reject "Report field exceeds the storage limit."
        text

    let private allowed name allowedValues element =
        let text = value name element
        if not (List.contains text allowedValues) then
            reject $"Invalid {name} value."
        text

    let private parseRecord (element: XElement) : Domain.Record =
        let row = one "row" element
        let ip = value "source_ip" row
        let mutable address = Unchecked.defaultof<IPAddress>
        if not (IPAddress.TryParse(ip, &address)) then reject "Invalid source IP address."
        let mutable count = 0L
        if not (Int64.TryParse(value "count" row, NumberStyles.None, CultureInfo.InvariantCulture, &count)) || count < 0L then
            reject "Invalid message count."
        let policy = one "policy_evaluated" row
        let identifiers = one "identifiers" element
        let authResults = one "auth_results" element
        { SourceIp = address.ToString()
          Count = count
          Disposition = allowed "disposition" [ "none"; "quarantine"; "reject" ] policy
          DkimAlignment = allowed "dkim" [ "pass"; "fail" ] policy
          SpfAlignment = allowed "spf" [ "pass"; "fail" ] policy
          HeaderFrom = value "header_from" identifiers
          PolicyEvaluatedXml = xmlField policy
          AuthResultsXml = xmlField authResults }

    let parse (policyDomain: string) (name: string) (content: byte array) (cancellationToken: CancellationToken) : Domain.Report =
        cancellationToken.ThrowIfCancellationRequested()
        let xml = expand name content cancellationToken
        let settings = XmlReaderSettings(DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = int64 maxExpandedBytes)
        use input = new MemoryStream(xml, false)
        use reader = XmlReader.Create(input, settings)
        let document =
            try XDocument.Load(reader)
            with :? XmlException -> reject "Report XML is malformed or prohibited."
        cancellationToken.ThrowIfCancellationRequested()
        let root = document.Root
        if isNull root || root.Name.LocalName <> "feedback" then reject "Invalid DMARC report root."
        let metadata = one "report_metadata" root
        let range = one "date_range" metadata
        let beginTime = unixTime "begin" range
        let endTime = unixTime "end" range
        if endTime < beginTime then reject "Invalid report interval."
        let policy = one "policy_published" root
        let domain = value "domain" policy
        if not (String.Equals(domain.TrimEnd('.'), policyDomain.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)) then
            reject "Report policy domain does not match the configured domain."
        let records = children "record" root
        if List.isEmpty records || records.Length > maxRecords then reject "Invalid report record count."
        { Organization = value "org_name" metadata
          ReporterEmail = value "email" metadata
          ReportId = value "report_id" metadata
          Domain = domain.ToLowerInvariant().TrimEnd('.')
          PeriodBegin = beginTime
          PeriodEnd = endTime
          ContentHash = Domain.sha256 xml
          Records = records |> List.map (fun record -> cancellationToken.ThrowIfCancellationRequested(); parseRecord record) }
