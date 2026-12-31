// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Backups

open System
open System.IO
open System.Net.Http
open System.Text.RegularExpressions
open System.Threading
open System.Xml
open System.Xml.Linq

/// Lets an XML reader take only a limited number of bytes for one step, because it keeps a whole tag in memory.
type private XmlStepStream(body: byte array, maximumStep: int64) =
    inherit MemoryStream(body)
    let mutable start = 0L
    member this.BeginStep() = start <- this.Position

    override this.Read(buffer: byte array, offset: int, count: int) =
        if this.Position - start > maximumStep then
            raise (InvalidDataException("BackupStorageAnswerElementTooLong"))
        base.Read(buffer, offset, count)

/// Reads every answer within limits before the storage SDK gets it. The SDK has no limits itself, and its XML reader
/// needs much more memory and time for deep or long elements than for the same bytes of a normal answer.
type BackupStorageAnswerLimit(inner: HttpMessageHandler) =
    inherit DelegatingHandler(inner)

    let mutable signingRegion: string option = None

    // A page has at most 1000 folders, and a key has at most 1024 bytes.
    static let maximumBytes = 2 * 1024 * 1024

    // S3 uses fewer than 5 levels, 5 attributes and 50 characters.
    static let maximumDepth = 16
    static let maximumAttributes = 16
    static let maximumNameLength = 256
    static let maximumElementBytes = 64L * 1024L

    static let readBody (response: HttpResponseMessage) (ct: CancellationToken) =
        task {
            use! answer = response.Content.ReadAsStreamAsync ct
            use bytes = new MemoryStream()
            let buffer = Array.zeroCreate<byte> 8192
            let mutable more = true
            while more do
                let! count = answer.ReadAsync(buffer.AsMemory(), ct)
                if count = 0 then more <- false
                elif bytes.Length + int64 count > int64 maximumBytes then
                    raise (InvalidDataException("BackupStorageAnswerTooLarge"))
                else bytes.Write(buffer, 0, count)
            return bytes.ToArray()
        }

    // The settings are those of the SDK, so both readers see the same elements.
    static let checkXml (body: byte array) =
        use bytes = new XmlStepStream(body, maximumElementBytes)
        use text = new StreamReader(bytes)
        use xml = new XmlTextReader(text, WhitespaceHandling = WhitespaceHandling.All, DtdProcessing = DtdProcessing.Ignore)
        let checkName () =
            if xml.Name.Length > maximumNameLength then
                raise (InvalidDataException("BackupStorageAnswerNameTooLong"))
        let readNext () =
            bytes.BeginStep()
            xml.Read()
        while readNext () do
            if xml.Depth > maximumDepth || xml.AttributeCount > maximumAttributes then
                raise (InvalidDataException("BackupStorageAnswerTooComplex"))
            checkName ()
            while xml.MoveToNextAttribute() do
                checkName ()

    // Only a list and an error are XML.
    static let isCopyMetadata (request: HttpRequestMessage) (response: HttpResponseMessage) =
        response.IsSuccessStatusCode
        && request.RequestUri.AbsolutePath.EndsWith("/backup.info", StringComparison.Ordinal)

    // The storage chose this text, and it goes into the signature of the next request. The SDK throws for a region that
    // cannot be a part of a host name.
    static let isRegionName (value: string) = Regex.IsMatch(value, @"\A[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\z")

    // An error of S3 has less than 1 KB, and a document in memory needs many times the size of its text.
    static let maximumErrorBytes = 8192

    /// The region of an error that says that the request was signed for another one.
    static let namedRegion (response: HttpResponseMessage) (body: byte array) =
        if response.IsSuccessStatusCode || body.Length = 0 || body.Length > maximumErrorBytes then
            None
        else
            try
                use bytes = new MemoryStream(body)
                use xml = XmlReader.Create(bytes, XmlReaderSettings(DtdProcessing = DtdProcessing.Prohibit))
                let error = XDocument.Load(xml).Root
                let valueOf name =
                    error.Elements()
                    |> Seq.tryFind (fun element -> element.Name.LocalName = name)
                    |> Option.map _.Value
                if valueOf "Code" = Some "AuthorizationHeaderMalformed" then
                    valueOf "Region" |> Option.filter isRegionName
                else
                    None
            with :? XmlException ->
                None

    static let readChecked (request: HttpRequestMessage) (response: HttpResponseMessage) ct =
        task {
            try
                let! body = readBody response ct
                if not (isCopyMetadata request response) then checkXml body
                return body
            with
            // The status of an error says enough without its body.
            | :? InvalidDataException | :? XmlException when not response.IsSuccessStatusCode -> return Array.empty
            | :? XmlException as error -> return raise (InvalidDataException("BackupStorageAnswerNotXml", error))
        }

    /// The region that the storage named in its last answer, when it refused the signature for another one.
    member _.SigningRegion = signingRegion

    member private _.Forward(request, ct) = base.SendAsync(request, ct)

    override this.SendAsync(request, ct) =
        task {
            signingRegion <- None
            use! response = this.Forward(request, ct)
            let! body = readChecked request response ct
            signingRegion <- namedRegion response body
            let answer =
                new HttpResponseMessage(
                    response.StatusCode,
                    Version = response.Version,
                    ReasonPhrase = response.ReasonPhrase,
                    RequestMessage = response.RequestMessage,
                    Content = new ByteArrayContent(body)
                )
            for header in response.Headers do
                answer.Headers.TryAddWithoutValidation(header.Key, header.Value) |> ignore
            for header in response.Content.Headers do
                if header.Key <> "Content-Length" then
                    answer.Content.Headers.TryAddWithoutValidation(header.Key, header.Value) |> ignore
            return answer
        }

    override _.Send(_, _) = raise (NotSupportedException())
