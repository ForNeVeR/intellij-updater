// SPDX-FileCopyrightText: 2026 intellij-updater contributors <https://github.com/ForNeVeR/intellij-updater>
//
// SPDX-License-Identifier: MIT

module IntelliJUpdater.Tests.MavenTests

open System
open System.Net
open System.Net.Http
open System.Net.Http.Headers
open System.Threading.Tasks
open IntelliJUpdater
open Xunit

let private MetadataUrl = Uri "https://example.invalid/metadata.xml"

let private Response status () = new HttpResponseMessage(status)

let private TooManyRequests (seconds: float) () =
    let response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
    response.Headers.RetryAfter <- RetryConditionHeaderValue(TimeSpan.FromSeconds seconds)
    response

let private Run (replies: (unit -> HttpResponseMessage) list) = task {
    let mutable calls = 0
    let delays = ResizeArray<TimeSpan>()
    let handler = {
        new HttpMessageHandler() with
            member _.SendAsync(request, _) =
                Assert.Equal(MetadataUrl, request.RequestUri)
                let n = calls
                calls <- calls + 1
                try Task.FromResult(replies[n]()) with e -> Task.FromException<HttpResponseMessage>(e)
    }
    use client = new HttpClient(handler)
    let get = Maven.GetMetadataWithDelay (fun d -> delays.Add d; Task.CompletedTask) client MetadataUrl
    let! status = task {
        try
            use! response = get
            return response.StatusCode
        with :? HttpRequestException as e ->
            return e.StatusCode.Value
    }
    return calls, (delays |> Seq.map (fun span -> span.TotalMilliseconds) |> Seq.toList), status
}

[<Fact>]
let ``Retry-After controls the delay before retrying 429``(): Task = task {
    let! result = Run [TooManyRequests 2.; Response HttpStatusCode.OK]
    Assert.Equal((2, [2000.], HttpStatusCode.OK), result)
}

[<Fact>]
let ``Server errors use exponential backoff``(): Task = task {
    let! result = Run [Response HttpStatusCode.BadGateway; Response HttpStatusCode.ServiceUnavailable; Response HttpStatusCode.OK]
    Assert.Equal((3, [250.; 500.], HttpStatusCode.OK), result)
}

[<Fact>]
let ``A network failure is retried``(): Task = task {
    let networkFailure () = raise (HttpRequestException("Connection failed"))
    let! result = Run [networkFailure; Response HttpStatusCode.OK]
    Assert.Equal((2, [250.], HttpStatusCode.OK), result)
}

[<Fact>]
let ``A permanent HTTP error fails immediately``(): Task = task {
    let! result = Run [Response HttpStatusCode.NotFound]
    Assert.Equal((1, [], HttpStatusCode.NotFound), result)
}

[<Fact>]
let ``A persistent rate limit is retried at most three times``(): Task = task {
    let! result = Run (List.replicate 4 (TooManyRequests 2.))
    Assert.Equal((4, [2000.; 2000.; 2000.], HttpStatusCode.TooManyRequests), result)
}

[<Fact>]
let ``A long Retry-After is not shortened``(): Task = task {
    let! result = Run [TooManyRequests 31.]
    Assert.Equal((1, [], HttpStatusCode.TooManyRequests), result)
}

[<Fact>]
let ``A successful request is not retried``(): Task = task {
    let! result = Run [Response HttpStatusCode.OK]
    Assert.Equal((1, [], HttpStatusCode.OK), result)
}
