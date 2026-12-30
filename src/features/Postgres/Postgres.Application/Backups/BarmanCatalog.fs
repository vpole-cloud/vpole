// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Backups

open System
open System.Collections.Generic
open System.Globalization
open System.IO
open System.Net
open System.Net.Http
open System.Text
open System.Threading
open System.Threading.Tasks
open Amazon.Runtime
open Amazon.S3
open Amazon.S3.Model
open Pole.Features.Backups.Contracts

/// Gives every client of one catalog read the same HTTP client, which the caller disposes.
type private CatalogHttpClientFactory(http: HttpClient) =
    inherit HttpClientFactory()
    override _.CreateHttpClient _ = http
    override _.UseSDKHttpClientCaching _ = false
    override _.DisposeHttpClientsAfterUse _ = false

[<RequireQualifiedAccess>]
module BarmanCatalog =
    let private validBackupId id =
        DateTime.TryParseExact(id, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None) |> fst

    let parseEntry (backupId: string) (metadata: string) =
        if not (validBackupId backupId) then
            raise (InvalidDataException("InvalidBackupCatalogId"))

        let fields = Dictionary<string, string>(StringComparer.Ordinal)
        use reader = new StringReader(metadata)
        let mutable line = reader.ReadLine()

        while not (isNull line) do
            let separator = line.IndexOf('=')
            if separator > 0 then
                let key = line.Substring(0, separator)
                if key = "status" || key = "end_time" then
                    if not (fields.TryAdd(key, line.Substring(separator + 1).Trim())) then
                        raise (InvalidDataException("DuplicateBackupInfoField"))
            line <- reader.ReadLine()

        match fields.TryGetValue("status") with
        | true, "DONE" ->
            match fields.TryGetValue("end_time") with
            | true, timestamp ->
                let mutable ended = DateTimeOffset.MinValue
                let offset = System.Text.RegularExpressions.Regex.IsMatch(timestamp, @"(?:Z|[+-]\d{2}:?\d{2})$")
                if not offset || not (DateTimeOffset.TryParse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.None, &ended)) then
                    raise (InvalidDataException("InvalidBackupEndTime"))
                Some(BackupCatalogEntry(backupId, ended.ToUniversalTime()))
            | _ -> raise (InvalidDataException("MissingBackupEndTime"))
        | true, ("EMPTY" | "STARTED" | "WAITING_FOR_WALS" | "SYNCING" | "FAILED") -> None
        | _ -> raise (InvalidDataException("InvalidBackupStatus"))

    let private readMetadata (client: #IAmazonS3) bucket key (ct: CancellationToken) =
        task {
            use! response = client.GetObjectAsync(GetObjectRequest(BucketName = bucket, Key = key), ct)
            let limit = 1024 * 1024
            use bytes = new MemoryStream()
            let buffer = Array.zeroCreate<byte> 8192
            let mutable more = true
            while more do
                let! count = response.ResponseStream.ReadAsync(buffer.AsMemory(), ct)
                if count = 0 then more <- false
                elif bytes.Length + int64 count > int64 limit then raise (InvalidDataException("BackupInfoTooLarge"))
                else bytes.Write(buffer, 0, count)
            return UTF8Encoding(false, true).GetString(bytes.ToArray())
        }

    // More than 27 years of daily copies. One page usually lists 1000 of them, but a storage may answer with less.
    let private maximumCopies = 10_000
    let private maximumPages = 100

    // The token goes into the URL of the next request. Storage builds it from a key, which has at most 1024 bytes.
    let private maximumTokenLength = 8192

    let readWith (client: #IAmazonS3) (archive: BackupArchiveLocation) ct =
        task {
            let prefix = String.Join('/', [| archive.Storage.Prefix.Trim('/'); archive.ServerName; "base" |] |> Array.filter (String.IsNullOrEmpty >> not)) + "/"
            let query = ListObjectsV2Request(BucketName = archive.Storage.Bucket, Prefix = prefix, Delimiter = "/")
            let entries = ResizeArray<BackupCatalogEntry>()
            let mutable more = true
            let mutable pages = 0
            let mutable copies = 0
            while more do
                let! page = client.ListObjectsV2Async(query, ct)
                pages <- pages + 1
                if not (isNull page.CommonPrefixes) then
                    copies <- copies + page.CommonPrefixes.Count
                    if copies > maximumCopies then raise (InvalidDataException("TooManyBackups"))
                    for folder in page.CommonPrefixes do
                        if isNull folder || not (folder.StartsWith(prefix, StringComparison.Ordinal) && folder.EndsWith("/", StringComparison.Ordinal)) then
                            raise (InvalidDataException("InvalidBackupPrefix"))
                        let id = folder.Substring(prefix.Length).TrimEnd('/')
                        if not (validBackupId id) then raise (InvalidDataException("InvalidBackupCatalogId"))
                        let! metadata = readMetadata client archive.Storage.Bucket (folder + "backup.info") ct
                        parseEntry id metadata |> Option.iter entries.Add
                more <- page.IsTruncated.GetValueOrDefault()
                if more && pages = maximumPages then raise (InvalidDataException("TooManyBackupCatalogPages"))
                if more && (String.IsNullOrEmpty(page.NextContinuationToken) || page.NextContinuationToken = query.ContinuationToken
                         || page.NextContinuationToken.Length > maximumTokenLength) then
                    raise (InvalidDataException("InvalidBackupCatalogPage"))
                query.ContinuationToken <- page.NextContinuationToken
            return entries |> Seq.sortByDescending _.CompletedAt |> Seq.toArray :> IReadOnlyList<_>
        }

    let private signingRegionHint (ex: AmazonS3Exception) =
        if ex.ErrorCode <> "AuthorizationHeaderMalformed" || String.IsNullOrEmpty ex.ResponseBody || ex.ResponseBody.Length > 8192 then None
        else
            try
                let settings = System.Xml.XmlReaderSettings(DtdProcessing = System.Xml.DtdProcessing.Prohibit, MaxCharactersInDocument = 8192L)
                use input = new StringReader(ex.ResponseBody)
                use reader = System.Xml.XmlReader.Create(input, settings)
                let response = System.Xml.Linq.XDocument.Load(reader)
                response.Root.Elements()
                |> Seq.tryFind (fun e -> e.Name.LocalName = "Region")
                |> Option.map _.Value
                |> Option.filter (fun value -> System.Text.RegularExpressions.Regex.IsMatch(value, "^[a-z0-9-]{1,64}$"))
            with :? System.Xml.XmlException -> None

    let read (http: HttpClient) (request: ListBackupCatalogRequest) (ct: CancellationToken) =
        task {
            use deadline = CancellationTokenSource.CreateLinkedTokenSource(ct)
            deadline.CancelAfter(TimeSpan.FromSeconds(30.))
            let endpoint = request.Archive.Storage.Endpoint
            let region = Amazon.Util.AWSSDKUtils.DetermineRegion(endpoint)
            let readRegion signingRegion =
                task {
                    // The SDK renews an S3 Express session in the background, outside this read and its time limit.
                    let config =
                        AmazonS3Config(ServiceURL = endpoint, AuthenticationRegion = signingRegion,
                                       ForcePathStyle = true, AllowAutoRedirect = false, MaxErrorRetry = 1,
                                       DisableS3ExpressSessionAuth = true,
                                       HttpClientFactory = CatalogHttpClientFactory(http))
                    use client = new AmazonS3Client(BasicAWSCredentials(request.Credentials.AccessKeyId, request.Credentials.SecretAccessKey), config)
                    return! readWith client request.Archive deadline.Token
                }
            try
                let! items =
                    task {
                        try
                            return! readRegion region
                        with :? AmazonS3Exception as ex ->
                            match signingRegionHint ex with
                            | Some hint when hint <> region ->
                                // Re-sign for the advertised bucket region against the same authorized endpoint.
                                return! readRegion hint
                            | _ -> return raise ex
                    }
                return ReadBackupCatalogOutcome(BackupCatalogContents(items))
            with
            | :? OperationCanceledException when not ct.IsCancellationRequested ->
                return ReadBackupCatalogOutcome(BackupCatalogTimeout())
            | :? AmazonS3Exception as ex ->
                let denied = ex.StatusCode = HttpStatusCode.Forbidden || ex.StatusCode = HttpStatusCode.Unauthorized
                return
                    if denied then ReadBackupCatalogOutcome(BackupCatalogAccessDenied())
                    else ReadBackupCatalogOutcome(BackupCatalogUnavailable())
            | :? InvalidDataException | :? DecoderFallbackException | :? FormatException | :? OverflowException ->
                return ReadBackupCatalogOutcome(BackupCatalogUnreadable())
            | :? HttpRequestException | :? IOException ->
                return ReadBackupCatalogOutcome(BackupCatalogUnavailable())
        }
