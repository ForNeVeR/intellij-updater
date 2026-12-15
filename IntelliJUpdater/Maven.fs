// SPDX-FileCopyrightText: 2025 Friedrich von Never <friedrich@fornever.me>
//
// SPDX-License-Identifier: MIT

module IntelliJUpdater.Maven

open System
open System.Net.Http
open System.Threading.Tasks
open System.Xml.Linq
open System.Xml.XPath

let ReadVersionsFromMetadata(content: string): string seq =
    let document = XDocument.Parse content
    document.XPathSelectElements "//metadata//versioning//versions//version"
    |> Seq.map(fun version ->
        let version = version.Value
        printfn $"Version found: {version}"
        version
    )


let private IsTransientStatus(code: int): bool =
    code = 429 || (code >= 500 && code <= 599)

let private IsTransientException(error: exn): bool =
    match error with
    | :? HttpRequestException as e -> not e.StatusCode.HasValue
    | :? TaskCanceledException as e -> e.InnerException :? TimeoutException
    | _ -> false

// Return only a successful response. The caller owns and disposes that response.
let internal GetMetadataWithDelay
    (delay: TimeSpan -> Task)
    (http: HttpClient)
    (url: Uri): Task<HttpResponseMessage> =
    let maxRetries = 3
    let maxRetryDelay = TimeSpan.FromSeconds 30.
    let backoff retry = TimeSpan.FromMilliseconds(float (250 * (1 <<< retry)))

    let rec get retry = task {
        let! result = task {
            try
                let! response = http.GetAsync(url)
                return Ok response
            with e when retry < maxRetries && IsTransientException e ->
                return Error ()
        }
        match result with
        | Error () ->
            do! delay (backoff retry)
            return! get (retry + 1)
        | Ok response when response.IsSuccessStatusCode ->
            return response
        | Ok response ->
            let retryDelay =
                use response = response
                let retryAfter = response.Headers.RetryAfter
                let waitFor =
                    if isNull retryAfter then
                        backoff retry
                    elif retryAfter.Delta.HasValue then
                        retryAfter.Delta.Value
                    elif retryAfter.Date.HasValue then
                        max TimeSpan.Zero (retryAfter.Date.Value - DateTimeOffset.UtcNow)
                    else
                        backoff retry
                // Don't sleep indefinitely, but don't retry sooner than the server permits.
                if retry < maxRetries && IsTransientStatus(int response.StatusCode) && waitFor <= maxRetryDelay then
                    waitFor
                else
                    response.EnsureSuccessStatusCode() |> ignore
                    TimeSpan.Zero
            do! delay retryDelay
            return! get (retry + 1)
    }
    get 0

let internal GetMetadata(http: HttpClient, url: Uri): Task<HttpResponseMessage> =
    GetMetadataWithDelay Task.Delay http url
