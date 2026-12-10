using System.Net;
using System.Text;
using FileFerry.Client.LoginFlow;
using FileFerry.Client.Retry;
using FileFerry.Client.WebDav;
using FileFerry.ContractTests;
using FileFerry.Core.Domain;
using FileFerry.Core.Fakes;
using FileFerry.Core.Ports;

namespace FileFerry.Client.Tests.LoginFlow;

/// <summary>
/// Unit tests for <see cref="LoginFlowV2Client"/> on crafted Nextcloud "Login flow v2" responses:
/// HTTP is stubbed with a scripted <see cref="HttpMessageHandler"/>, pauses with a deterministic fake.
/// Also pins that secrets never leak into <c>ToString()</c> or error output.
/// </summary>
[Trait("Category", "Unit")]
public sealed class LoginFlowV2ClientTests
{
    private const string PollToken = "Ad0MS3JPFP2VdNxQVt6PJX7UvzFtHc3W3dS7xS-nkA9Lq4lP";
    private const string AppPassword = "abcde-fghij-klmno-pqrst-uvwxy";

    /// <summary>
    /// Init response as POST index.php/login/v2 answers it: a server object, a consent URL and a poll endpoint.
    /// </summary>
    private const string InitFixture = """
        {
          "server": { "name": "Home", "host": "cloud.example", "version": "16.0.0.7",
                      "filters": { "mode": "whitelist", "unreachable": false } },
          "login": "https://cloud.example/login/v2/flow?token=4TsAHHGhvH5RChDyV9zBbD6WdkEqeP-p",
          "poll": { "token": "Ad0MS3JPFP2VdNxQVt6PJX7UvzFtHc3W3dS7xS-nkA9Lq4lP",
                    "endpoint": "https://cloud.example/index.php/login/v2/poll" }
        }
        """;

    /// <summary>
    /// Poll response after consent (200): flow v2 answers "server" as a URL string, not an object.
    /// </summary>
    private const string PollApprovedFixture = """
        {
          "server": "https://cloud.example",
          "loginName": "alice",
          "appPassword": "abcde-fghij-klmno-pqrst-uvwxy"
        }
        """;

    private static readonly Uri ServerBase = new("https://cloud.example/");

    [Fact]
    public async Task Start_ParsesInitFixture()
    {
        var handler = new ScriptedHandler(
            Json(HttpStatusCode.OK, InitFixture));
        var flow = new LoginFlowV2Client(new HttpClient(handler));

        var challenge = await flow.StartAsync(ServerBase, CT);

        challenge.AssertOk();
        Assert.Equal("https://cloud.example/login/v2/flow?token=4TsAHHGhvH5RChDyV9zBbD6WdkEqeP-p",
            challenge.Value.LoginUrl.ToString());
        Assert.Equal("https://cloud.example/index.php/login/v2/poll", challenge.Value.PollEndpoint.ToString());
        Assert.Equal(PollToken, challenge.Value.PollToken);
        Assert.Equal("Home", challenge.Value.ServerName);
        Assert.Equal("16.0.0.7", challenge.Value.ServerVersion);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://cloud.example/index.php/login/v2", request.RequestUri!.ToString());
        Assert.Equal("FileFerry", request.Headers.UserAgent.ToString());
    }

    [Fact]
    public async Task Start_SubdirectoryServer_AppendsIndexPathUnderPrefix()
    {
        var handler = new ScriptedHandler(Json(HttpStatusCode.OK, InitFixture));
        var flow = new LoginFlowV2Client(new HttpClient(handler));

        await flow.StartAsync(new Uri("https://host.example/cloud"), CT);

        Assert.Equal("https://host.example/cloud/index.php/login/v2", Assert.Single(handler.Requests).RequestUri!.ToString());
    }

    [Fact]
    public async Task Start_UnknownRoute_ReportsNotFoundWithoutBody()
    {
        var handler = new ScriptedHandler(Text(HttpStatusCode.NotFound, "<html>404</html>"));
        var flow = new LoginFlowV2Client(new HttpClient(handler));

        var error = (await flow.StartAsync(ServerBase, CT)).Error;

        Assert.Equal(ErrorKind.NotFound, error.Kind);
        Assert.Contains("login/v2", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Start_NetworkDown_ReportsNetwork()
    {
        var flow = new LoginFlowV2Client(new HttpClient(new ScriptedHandler(
            new HttpRequestException("no route to host"))));

        var error = (await flow.StartAsync(ServerBase, CT)).Error;

        Assert.Equal(ErrorKind.Network, error.Kind);
    }

    [Fact]
    public async Task Start_LoginUrlOnForeignHost_RefusesBeforeAnyWebViewOpens()
    {
        // the password screen must open on the host the user typed: a login URL from elsewhere
        // is a lying server or a rewriting attacker in flight — the flow stops at the init
        var foreign = InitFixture.Replace(
            "https://cloud.example/login/v2/flow", "https://evil.example/login/v2/flow");
        var flow = new LoginFlowV2Client(new HttpClient(new ScriptedHandler(
            Json(HttpStatusCode.OK, foreign))));

        var error = (await flow.StartAsync(ServerBase, CT)).Error;

        Assert.Equal(ErrorKind.Unknown, error.Kind);
        Assert.DoesNotContain("evil.example", error.Message, StringComparison.Ordinal); // the line names the trusted host, not the foreign one
    }

    [Fact]
    public async Task Start_PollEndpointOnForeignHost_Refuses()
    {
        // the poll would carry the secret token away: an off-origin endpoint is refused the same way
        var foreign = InitFixture.Replace(
            "https://cloud.example/index.php/login/v2/poll", "https://evil.example/index.php/login/v2/poll");
        var flow = new LoginFlowV2Client(new HttpClient(new ScriptedHandler(
            Json(HttpStatusCode.OK, foreign))));

        var error = (await flow.StartAsync(ServerBase, CT)).Error;

        Assert.Equal(ErrorKind.Unknown, error.Kind);
        Assert.DoesNotContain(PollToken, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Poll_CredentialsCarryTheEnteredBase_NotAServerUrl()
    {
        // the account's server is the address the user entered; a "server" field pointing
        // elsewhere decorates the name but never relocates the account
        var flow = new LoginFlowV2Client(new HttpClient(new ScriptedHandler(
            Json(HttpStatusCode.OK, PollApprovedFixture))));

        var outcome = await flow.PollAsync(
            Challenge() with { ServerBaseUrl = new Uri("https://cloud.example/cloud/") }, CT);

        outcome.AssertOk();
        Assert.Equal("https://cloud.example/cloud/", outcome.Value.Credentials!.ServerBaseUrl.ToString());
    }

    [Fact]
    public async Task Poll_WhileUserDecides_ReturnsPending()
    {
        // the poll endpoint answers 404 until the user has consented — that is Pending, not an error
        var flow = new LoginFlowV2Client(new HttpClient(new ScriptedHandler(
            Text(HttpStatusCode.NotFound, string.Empty))));

        var outcome = await flow.PollAsync(Challenge(), CT);

        outcome.AssertOk();
        Assert.Equal(LoginPollStatus.Pending, outcome.Value.Status);
    }

    [Fact]
    public async Task Poll_Legacy400_StillPending()
    {
        var flow = new LoginFlowV2Client(new HttpClient(new ScriptedHandler(
            Text(HttpStatusCode.BadRequest, string.Empty))));

        var outcome = await flow.PollAsync(Challenge(), CT);

        outcome.AssertOk();
        Assert.Equal(LoginPollStatus.Pending, outcome.Value.Status);
    }

    [Fact]
    public async Task Poll_ApprovedFixture_ReturnsCredentials_AndPollPostsToken()
    {
        var handler = new ScriptedHandler(Json(HttpStatusCode.OK, PollApprovedFixture));
        var flow = new LoginFlowV2Client(new HttpClient(handler));

        var outcome = await flow.PollAsync(Challenge(), CT);

        outcome.AssertOk();
        var credentials = outcome.Value.Credentials!;
        Assert.Equal("alice", credentials.LoginName);
        Assert.Equal(AppPassword, credentials.AppPassword);
        Assert.Equal("https://cloud.example/", credentials.ServerBaseUrl.ToString());
        Assert.Equal("16.0.0.7", credentials.ServerVersion);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://cloud.example/index.php/login/v2/poll", request.RequestUri!.ToString());
        Assert.Equal($"token={Uri.EscapeDataString(PollToken)}", handler.Bodies[0]);
    }

    [Fact]
    public async Task Poll_ApprovedServerAsUrlString_DerivesServerNameFromHost()
    {
        // flow v2 answers "server" as a URL string rather than an object; parsing must not lose credentials.
        var flow = new LoginFlowV2Client(new HttpClient(new ScriptedHandler(
            Json(HttpStatusCode.OK, """
                {
                  "server": "https://nc.example",
                  "loginName": "alice",
                  "appPassword": "abcde-fghij-klmno-pqrst-uvwxy"
                }
                """))));

        var outcome = await flow.PollAsync(Challenge() with { ServerName = string.Empty }, CT);

        outcome.AssertOk();
        var credentials = outcome.Value.Credentials!;
        Assert.Equal("alice", credentials.LoginName);
        Assert.Equal("nc.example", credentials.ServerName);
    }

    [Fact]
    public async Task Poll_ApprovedLegacyServerObject_KeepsNameAndVersion()
    {
        var flow = new LoginFlowV2Client(new HttpClient(new ScriptedHandler(
            Json(HttpStatusCode.OK, """
                {
                  "server": { "name": "Home", "version": "30.0.2" },
                  "loginName": "alice",
                  "appPassword": "abcde-fghij-klmno-pqrst-uvwxy"
                }
                """))));

        var outcome = await flow.PollAsync(Challenge() with { ServerName = string.Empty, ServerVersion = string.Empty }, CT);

        outcome.AssertOk();
        var credentials = outcome.Value.Credentials!;
        Assert.Equal("Home", credentials.ServerName);
        Assert.Equal("30.0.2", credentials.ServerVersion);
    }

    [Fact]
    public async Task Poll_GarbageBody_FailsUnknownWithoutLeakingToken()
    {
        var flow = new LoginFlowV2Client(new HttpClient(new ScriptedHandler(
            Text(HttpStatusCode.OK, "<!doctype html>proxy error"))));

        var error = (await flow.PollAsync(Challenge(), CT)).Error;

        Assert.Equal(ErrorKind.Unknown, error.Kind);
        Assert.DoesNotContain(PollToken, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Complete_PollsWhilePending_ThenReturnsCredentials()
    {
        var handler = new ScriptedHandler(
            Text(HttpStatusCode.NotFound, string.Empty),
            Text(HttpStatusCode.NotFound, string.Empty),
            Json(HttpStatusCode.OK, PollApprovedFixture));
        var delay = new RecordingDelay();
        var flow = new LoginFlowV2Client(new HttpClient(handler), LoginFlowOptions.Defaults, delay);

        var credentials = await flow.CompleteAsync(Challenge(), CT);

        credentials.AssertOk();
        Assert.Equal("alice", credentials.Value.LoginName);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(2, delay.Delays.Count); // pause only between attempts, not after the last one
        Assert.All(delay.Delays, d => Assert.Equal(LoginFlowOptions.Defaults.PollInterval, d));
    }

    [Fact]
    public async Task Complete_RateLimited_BacksOffAndKeepsWaiting()
    {
        var handler = new ScriptedHandler(
            Text((HttpStatusCode)429, string.Empty),
            Json(HttpStatusCode.OK, PollApprovedFixture));
        var delay = new RecordingDelay();
        var flow = new LoginFlowV2Client(new HttpClient(handler), LoginFlowOptions.Defaults, delay);

        var credentials = await flow.CompleteAsync(Challenge(), CT);

        credentials.AssertOk();
        var expected = LoginFlowOptions.Defaults.PollInterval * LoginFlowOptions.Defaults.RateLimitBackoffFactor;
        Assert.Equal(expected, Assert.Single(delay.Delays));
    }

    [Fact]
    public async Task Complete_PermanentFailure_StopsImmediately()
    {
        var handler = new ScriptedHandler(Text(HttpStatusCode.Forbidden, "IP banned"));
        var delay = new RecordingDelay();
        var flow = new LoginFlowV2Client(new HttpClient(handler), LoginFlowOptions.Defaults, delay);

        var error = (await flow.CompleteAsync(Challenge(), CT)).Error;

        Assert.Equal(ErrorKind.PermissionLost, error.Kind);
        Assert.Single(handler.Requests); // no retries on a permanent failure
        Assert.Empty(delay.Delays);
    }

    [Fact]
    public async Task Complete_NeverApproved_GivesUpAfterMaxWait()
    {
        var options = LoginFlowOptions.Defaults with
        {
            PollInterval = TimeSpan.FromSeconds(1),
            MaxWait = TimeSpan.FromSeconds(2),
        };
        var handler = new ScriptedHandler(Text(HttpStatusCode.NotFound, string.Empty));
        var clock = new MutableClock();
        var delay = new RecordingDelay(clock);
        var flow = new LoginFlowV2Client(new HttpClient(handler), options, delay, clock);

        var error = (await flow.CompleteAsync(Challenge(), CT)).Error;

        Assert.Equal(ErrorKind.Network, error.Kind);
        Assert.Equal(2, delay.Delays.Count); // pause budget equals MaxWait — no more
        Assert.Equal(TimeSpan.FromSeconds(2), TimeSpan.FromTicks(delay.Delays.Sum(static d => d.Ticks)));
    }

    /// <summary>
    /// The window is wall-clock: slow polls spend it themselves, not only the pauses between
    /// them — a sum of pauses alone lets the "did not confirm in time" promise stretch forever.
    /// </summary>
    [Fact]
    public async Task Complete_SlowPolls_GiveUpOnWallClock_NotOnPauseSum()
    {
        var clock = new MutableClock();
        var options = LoginFlowOptions.Defaults with
        {
            PollInterval = TimeSpan.FromMilliseconds(1),
            MaxWait = TimeSpan.FromSeconds(2),
        };
        var handler = new SlowPollHandler(clock, TimeSpan.FromSeconds(1));
        var flow = new LoginFlowV2Client(
            new HttpClient(handler), options, new RecordingDelay(clock), clock);

        var error = (await flow.CompleteAsync(Challenge(), CT)).Error;

        Assert.Equal(ErrorKind.Network, error.Kind);
        Assert.Equal(2, handler.Requests); // each slow poll itself eats a second of the window
    }

    [Fact]
    public void Secrets_AreMaskedInDiagnostics()
    {
        var challenge = Challenge();
        Assert.DoesNotContain(PollToken, challenge.ToString(), StringComparison.Ordinal);

        var credentials = LoginPollOutcome.Authorized(new LoginCredentials(
            ServerBase, "alice", AppPassword, "Home", "16.0.0.7")).Credentials!;
        Assert.DoesNotContain(AppPassword, credentials.ToString(), StringComparison.Ordinal);
    }

    private static readonly CancellationToken CT = CancellationToken.None;

    /// <summary>
    /// The port speaks results, not exceptions: a page served instead of JSON (proxy outage,
    /// captive portal) is refused by the reader in a way the JSON family never sees, and a body
    /// cut mid-stream is louder still. Both must read as "not Nextcloud" - the flow runs behind
    /// a browser whose command must never take an exception through the port.
    /// </summary>
    [Fact]
    public async Task Start_PageInsteadOfJson_FailsAsResultNotException()
    {
        var flow = new LoginFlowV2Client(new HttpClient(new ScriptedHandler(
            Text(HttpStatusCode.OK, "<html><body>gateway down</body></html>", "text/html"))));

        var result = await flow.StartAsync(ServerBase, CT);

        Assert.True(result.IsFailure);
    }

    /// <summary>
    /// The same door from the transport side: the answer ends before its bytes do.
    /// </summary>
    [Fact]
    public async Task Start_BodyCutMidway_FailsAsResultNotException()
    {
        // scripted by function on purpose: the headers arrive and the body dies mid-stream,
        // exactly as a connection cut after the first bytes of the answer behaves
        var flow = new LoginFlowV2Client(new HttpClient(new ScriptedHandler(
            () => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new CutMidJson() }))));

        var result = await flow.StartAsync(ServerBase, CT);

        Assert.True(result.IsFailure);
    }

    /// <summary>
    /// The same door over a real socket: headers arrive, the first byte lands, then the
    /// connection dies mid-body. The transport speaks of it as a transport failure - no JSON
    /// family name at all - and even that must not escape through the port.
    /// </summary>
    [Fact]
    public async Task Start_TransportCutMidBody_FailsAsResultNotException()
    {
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        try
        {
            var served = Task.Run(async () =>
            {
                var context = await listener.GetContextAsync();
                context.Response.StatusCode = 200;
                context.Response.ContentType = "application/json";
                context.Response.ContentLength64 = 100;
                context.Response.OutputStream.Write(System.Text.Encoding.UTF8.GetBytes("{"));
                context.Response.OutputStream.Flush();
                context.Response.Abort(); // the pipe is cut while the body is still owed
            });

            var flow = new LoginFlowV2Client(new HttpClient());
            var result = await flow.StartAsync(new Uri($"http://127.0.0.1:{port}/"), CT);

            Assert.True(result.IsFailure);
            await served;
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>
    /// The pre-auth handshake reads under the transport's ceiling like every other body: a
    /// valid shape grown past the cap describes a broken - or hostile - server, and the excess
    /// beyond the cap must never be read at all.
    /// </summary>
    [Fact]
    public async Task Start_InitBodyOverTheCap_RefusedWithoutReadingTheExcess()
    {
        var (content, bytesRead) = OversizedJson.Handshake(
            "{\"login\":\"https://cloud.example/f\",\"poll\":{\"token\":\"t\",\"endpoint\":\"https://cloud.example/poll\"}}");
        var flow = new LoginFlowV2Client(new HttpClient(new ScriptedHandler(
            () => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content }))));

        var result = await flow.StartAsync(ServerBase, CT);

        Assert.True(result.IsFailure);
        Assert.True(bytesRead() <= DavTransport.MetadataBodyCapBytes + 128 * 1024,
            $"the reader swallowed {bytesRead()} bytes - the cap was not enforced");
    }

    /// <summary>
    /// Challenge stitched from the same fixture pair.
    /// </summary>
    private static LoginChallenge Challenge() => new(
        ServerBase,
        new Uri("https://cloud.example/login/v2/flow?token=4TsAHHGhvH5RChDyV9zBbD6WdkEqeP-p"),
        new Uri("https://cloud.example/index.php/login/v2/poll"),
        PollToken,
        "Home",
        "16.0.0.7");

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => Text(status, body, "application/json");

    private static HttpResponseMessage Text(HttpStatusCode status, string body, string mediaType = "text/plain")
        => new(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) };

    /// <summary>
    /// Scripted "server": replays pre-recorded responses; a thrown exception is a network failure.
    /// </summary>
    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Func<Task<HttpResponseMessage>>[] _script;
        private int _index;

        /// <summary>
        /// All requests that reached the "server" (for checking URLs/methods).
        /// </summary>
        public List<HttpRequestMessage> Requests { get; } = [];

        /// <summary>
        /// Request bodies in arrival order (for checking the poll form shape).
        /// </summary>
        public List<string> Bodies { get; } = [];

        /// <summary>
        /// Script of ready responses; a thrown exception emulates a network failure.
        /// </summary>
        internal ScriptedHandler(params Func<Task<HttpResponseMessage>>[] script) => _script = script;

        /// <summary>
        /// Script of concrete responses (wrapper over the function-based ctor).
        /// </summary>
        internal ScriptedHandler(params HttpResponseMessage[] responses)
            : this([.. responses.Select<HttpResponseMessage, Func<Task<HttpResponseMessage>>>(r => () => Task.FromResult(Clone(r)))])
        {
        }

        /// <summary>
        /// Script with a single "network failure" — the thrown exception emulates a lost connection.
        /// </summary>
        internal ScriptedHandler(Exception networkFailure)
            : this([() => throw networkFailure])
        {
        }

        /// <inheritdoc />
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(ct));
            var respond = _script[Math.Min(_index, _script.Length - 1)]; // the tail repeats — "always 400" etc.
            _index++;
            return await respond();
        }

        private static HttpResponseMessage Clone(HttpResponseMessage response)
        {
            var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            var clone = new HttpResponseMessage(response.StatusCode) { Content = new StringContent(body) };
            foreach (var header in response.Content.Headers)
            {
                clone.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            return clone;
        }
    }

    /// <summary>
    /// Deterministic pause mechanics: records the requested duration instead of sleeping.
    /// </summary>
    private sealed class RecordingDelay(MutableClock? clock = null) : ITaskDelay
    {
        /// <summary>
        /// Recorded pauses (in policy units).
        /// </summary>
        public List<TimeSpan> Delays { get; } = [];

        /// <inheritdoc />
        public Task DelayAsync(TimeSpan delay, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Delays.Add(delay);
            clock?.Advance(delay); // pauses spend real window too
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Answers "still pending" (404) while charging the clock for the time each poll takes.
    /// </summary>
    private sealed class SlowPollHandler(MutableClock clock, TimeSpan cost) : HttpMessageHandler
    {
        /// <summary>Polls seen so far.</summary>
        public int Requests { get; private set; }

        /// <inheritdoc />
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            clock.Advance(cost);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent(string.Empty),
            });
        }
    }

    /// <summary>
    /// A body that dies mid-stream after real bytes: the transport reports the cut the way a
    /// dropped connection reports it - not as the JSON family - at the exact place the port
    /// must stay calm.
    /// </summary>
    private sealed class CutMidJson : HttpContent
    {
        /// <inheritdoc />
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes("""{"login": """));
            await stream.FlushAsync();
            throw new HttpRequestException(
                "The response ended prematurely.", new IOException("The response ended prematurely."));
        }

        /// <inheritdoc />
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
