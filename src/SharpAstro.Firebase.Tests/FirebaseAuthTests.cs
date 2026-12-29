using System.Buffers.Text;
using System.Net;
using System.Text;
using System.Text.Json;
using Shouldly;
using Xunit;

namespace SharpAstro.Firebase.Tests;

/// <summary>
/// The ways in to a project against a fake HTTP handler: what is asked of GitHub and of Firebase, what it means
/// when the person says no or never comes, and which failures end a stored login and which must not.
/// </summary>
public class FirebaseAuthTests
{
    private const string Code = """
        {"device_code":"dev-1","user_code":"WDJB-MJHT","verification_uri":"https://github.com/login/device","expires_in":900,"interval":5}
        """;
    private const string Pending = """{"error":"authorization_pending","error_description":"still pending"}""";
    private const string Yes = """{"access_token":"gho_secret","token_type":"bearer","scope":""}""";

    private static readonly string IdToken =
        "h." + Base64Url.EncodeToString("""
            {"user_id":"uid-1","firebase":{"identities":{"github.com":["583231"]},"sign_in_provider":"github.com"}}
            """u8) + ".s";

    private static readonly string SignedIn =
        $$"""{"localId":"uid-1","idToken":"{{IdToken}}","refreshToken":"ref-1","expiresIn":"3600"}""";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>GitHub, which gives its answers one after the other and the last one for good; and Firebase.</summary>
    private sealed class Servers
    {
        private readonly Queue<Func<HttpResponseMessage>> _gitHub;

        public Servers(params Func<HttpResponseMessage>[] gitHub)
        {
            _gitHub = new(gitHub);
            Http = new FakeHttp((req, _) => req.RequestUri!.Host == "github.com"
                ? (_gitHub.Count > 1 ? _gitHub.Dequeue() : _gitHub.Peek())()
                : Firebase());
            Client = new HttpClient(Http);
            Auth = new FirebaseAuth(new("the-key", "proj", "https://proj-default-rtdb.example.app"), Client, Time);
        }

        public Func<HttpResponseMessage> Firebase { get; set; } = Says(SignedIn);
        public SkippingTime Time { get; } = new();
        public FakeHttp Http { get; }
        public HttpClient Client { get; }
        public FirebaseAuth Auth { get; }

        public async Task<GitHubLogin> StartAsync() => (await Auth.StartGitHubLoginAsync("client-1", Ct)).Value.ShouldNotBeNull();
        public async Task<FirebaseSession> SessionAsync() => (await Auth.ResumeAsync("ref-1", Ct)).Value.ShouldNotBeNull();
    }

    private static Func<HttpResponseMessage> Says(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        () => FakeHttp.Json(json, status);

    private static Func<HttpResponseMessage> Fails(string message, HttpStatusCode status = HttpStatusCode.BadRequest) =>
        Says($$"""{"error":{"message":"{{message}}","code":{{(int)status}} } }""", status);

    private static HttpResponseMessage Away() => throw new HttpRequestException("no route");

    private static string Renewed(string idToken, string refreshToken) =>
        $$"""{"user_id":"uid-1","id_token":"{{idToken}}","refresh_token":"{{refreshToken}}","expires_in":"3600"}""";

    // ---- GitHub -----------------------------------------------------------------------------

    [Fact]
    public async Task GitHub_ShowsACode_WaitsForThePerson_AndSignsIn()
    {
        var servers = new Servers(Says(Code), Says(Pending), Says(Yes));

        var login = await servers.StartAsync();
        login.UserCode.ShouldBe("WDJB-MJHT");
        login.Address.ShouldBe(new Uri("https://github.com/login/device"));
        login.ExpiresAt.ShouldBe(servers.Time.GetUtcNow().AddMinutes(15));

        var session = (await login.WaitAsync(Ct)).Value.ShouldNotBeNull();
        session.Uid.ShouldBe("uid-1");
        session.GitHubId.ShouldBe("583231");
        session.RefreshToken.ShouldBe("ref-1");

        servers.Time.Waits.ShouldBe([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)]);
        const string question = "client_id=client-1&device_code=dev-1&grant_type=urn%3Aietf%3Aparams%3Aoauth%3Agrant-type%3Adevice_code";
        var asked = servers.Http.Requests;
        asked.ShouldAllBe(r => r.Method == HttpMethod.Post && r.Accept == "application/json");
        asked.Take(3).Select(r => (r.Uri.ToString(), r.Body)).ShouldBe([
            ("https://github.com/login/device/code", "client_id=client-1"),
            ("https://github.com/login/oauth/access_token", question),
            ("https://github.com/login/oauth/access_token", question)]);
        asked[3].Uri.ToString().ShouldBe("https://identitytoolkit.googleapis.com/v1/accounts:signInWithIdp?key=the-key");
        using var body = JsonDocument.Parse(asked[3].Body.ShouldNotBeNull());
        CloudJson.StringOr(body.RootElement, "postBody").ShouldBe("access_token=gho_secret&providerId=github.com");
        CloudJson.IsTrue(body.RootElement, "returnSecureToken").ShouldBeTrue();
        asked.Count.ShouldBe(4);
    }

    [Theory]
    [InlineData("""{"error":"slow_down","interval":12}""", 12)] // GitHub names the new interval
    [InlineData("""{"error":"slow_down"}""", 10)]               // the standard adds five seconds
    [InlineData("", 10)]                                        // the network is away meanwhile
    public async Task GitHub_AskedTooFast_OrOutOfReach_IsAskedLessOften(string answer, int seconds)
    {
        var servers = new Servers(Says(Code), answer.Length > 0 ? Says(answer) : Away, Says(Pending), Says(Yes));

        (await (await servers.StartAsync()).WaitAsync(Ct)).Ok.ShouldBeTrue();

        servers.Time.Waits.ShouldBe([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(seconds), TimeSpan.FromSeconds(seconds)]);
    }

    [Theory]
    [InlineData("access_denied", SignInProblem.Declined)]
    [InlineData("expired_token", SignInProblem.Expired)]
    [InlineData("incorrect_client_credentials", SignInProblem.Refused)]
    public async Task GitHub_ANo_SaysWhichOne(string code, SignInProblem problem)
    {
        var servers = new Servers(Says(Code), Says($$"""{"error":"{{code}}"}"""));

        (await (await servers.StartAsync()).WaitAsync(Ct)).ShouldBe(new(null, problem, code));

        servers.Http.Requests.ShouldAllBe(r => r.Uri.Host == "github.com"); // nothing for Firebase to do
    }

    [Fact]
    public async Task GitHub_NobodyEntersTheCode_EndsWhenTheCodeDoes()
    {
        var servers = new Servers(Says(Code), Says(Pending));

        (await (await servers.StartAsync()).WaitAsync(Ct)).Problem.ShouldBe(SignInProblem.Expired);

        servers.Time.Waits.Count.ShouldBe(180); // every five seconds for a quarter of an hour, and then no more
    }

    [Fact]
    public async Task GitHub_AStartThatFails_SaysWhy()
    {
        async Task<SignInResult<GitHubLogin>> Start(Func<HttpResponseMessage> answer) =>
            await new Servers(answer).Auth.StartGitHubLoginAsync("client-1", Ct);

        (await Start(Says("""{"error":"device_flow_disabled"}"""))).ShouldBe(new(null, SignInProblem.Refused, "device_flow_disabled"));
        (await Start(Says("""{"error":"Not Found"}""", HttpStatusCode.NotFound))).ShouldBe(new(null, SignInProblem.Refused, "Not Found"));
        (await Start(Away)).Problem.ShouldBe(SignInProblem.Unreachable);
        // The app has the system open the address, so it is a web page or nothing.
        (await Start(Says(Code.Replace("https://github.com/login/device", "file:///c:/x.exe")))).Problem.ShouldBe(SignInProblem.Refused);
    }

    [Fact]
    public async Task GitHub_FirebaseAwayAfterTheYes_NeedsNoSecondCode()
    {
        var servers = new Servers(Says(Code), Says(Yes)) { Firebase = Away };
        var login = await servers.StartAsync();

        (await login.WaitAsync(Ct)).Problem.ShouldBe(SignInProblem.Unreachable);
        servers.Firebase = Says(SignedIn);
        (await login.WaitAsync(Ct)).Ok.ShouldBeTrue();

        servers.Http.Requests.Count(r => r.Uri.AbsolutePath == "/login/oauth/access_token").ShouldBe(1);
    }

    [Fact]
    public async Task ARefusal_NamesTheCode_AndNotTheTokenItQuotes()
    {
        var servers = new Servers(Says(Code), Says(Yes))
        {
            Firebase = Fails("INVALID_CREDENTIAL_OR_PROVIDER_ID : Invalid IdP response/credential: http://localhost?access_token=gho_secret"),
        };

        var refused = await (await servers.StartAsync()).WaitAsync(Ct);

        refused.ShouldBe(new(null, SignInProblem.Refused, "INVALID_CREDENTIAL_OR_PROVIDER_ID"));
    }

    // ---- the login kept from last time ------------------------------------------------------

    [Fact]
    public async Task Resume_IsTheSameAccountAgain()
    {
        var servers = new Servers { Firebase = Says(Renewed(IdToken, "ref-1")) };

        var resumed = await servers.Auth.ResumeAsync("ref/1", Ct);

        var session = resumed.Value.ShouldNotBeNull();
        (session.Uid, session.GitHubId, session.RefreshToken).ShouldBe(("uid-1", "583231", "ref-1"));
        (await session.TokenAsync(Ct)).ShouldBe(IdToken);
        var asked = servers.Http.Requests.ShouldHaveSingleItem();
        asked.Uri.ToString().ShouldBe("https://securetoken.googleapis.com/v1/token?key=the-key");
        asked.Body.ShouldBe("grant_type=refresh_token&refresh_token=ref%2F1");
        // What an app writes into its log holds no token.
        resumed.ToString().ShouldNotContain("ref-1");
        resumed.ToString().ShouldNotContain(IdToken);
    }

    [Theory]
    [InlineData("TOKEN_EXPIRED", 400, SignInProblem.Ended)]
    [InlineData("USER_DISABLED", 400, SignInProblem.Ended)]
    [InlineData("USER_NOT_FOUND", 400, SignInProblem.Ended)]
    [InlineData("INVALID_REFRESH_TOKEN", 400, SignInProblem.Ended)]
    [InlineData("API key not valid. Please pass a valid API key.", 400, SignInProblem.Refused)]
    [InlineData("Requests from referer <empty> are blocked.", 403, SignInProblem.Refused)]
    [InlineData("QUOTA_EXCEEDED", 429, SignInProblem.Unreachable)]
    [InlineData("The service is currently unavailable.", 503, SignInProblem.Unreachable)]
    public async Task Resume_OnlyTheEndOfTheLoginItself_IsItsEnd(string message, int status, SignInProblem problem)
    {
        var servers = new Servers { Firebase = Fails(message, (HttpStatusCode)status) };

        (await servers.Auth.ResumeAsync("ref-1", Ct)).ShouldBe(new(null, problem, message));
    }

    [Fact]
    public async Task Resume_WithNoServerToAsk_IsUnreachable_AndOnlyTheCallersCancelThrows()
    {
        var servers = new Servers { Firebase = Away };
        (await servers.Auth.ResumeAsync("ref-1", Ct)).Problem.ShouldBe(SignInProblem.Unreachable);

        servers.Firebase = () => throw new TaskCanceledException("the request took too long");
        (await servers.Auth.ResumeAsync("ref-1", Ct)).Problem.ShouldBe(SignInProblem.Unreachable);

        servers.Firebase = () => new(HttpStatusCode.OK) { Content = new StringContent("<html>Welcome to our wifi</html>") };
        (await servers.Auth.ResumeAsync("ref-1", Ct)).Problem.ShouldBe(SignInProblem.Unreachable);

        await Should.ThrowAsync<OperationCanceledException>(() => servers.Auth.ResumeAsync("ref-1", new CancellationToken(true)));
    }

    // ---- the session ------------------------------------------------------------------------

    [Fact]
    public async Task Session_TellsOfANewRefreshToken_AndUsesItFromThenOn()
    {
        var servers = new Servers { Firebase = Says(Renewed("tok-1", "ref-1")) };
        var session = await servers.SessionAsync();
        var told = new List<string>();
        session.RefreshTokenChanged += told.Add;
        session.RefreshTokenChanged += _ => throw new InvalidOperationException("a handler's own trouble");

        servers.Time.Advance(TimeSpan.FromMinutes(56)); // inside the five minutes before the hour is over
        (await session.TokenAsync(Ct)).ShouldBe("tok-1");
        told.ShouldBeEmpty(); // renewed, and the refresh token is the one it was

        servers.Firebase = Says(Renewed("tok-2", "ref-2"));
        servers.Time.Advance(TimeSpan.FromHours(2));
        (await session.TokenAsync(Ct)).ShouldBe("tok-2");
        told.ShouldBe(["ref-2"]);

        servers.Time.Advance(TimeSpan.FromHours(2));
        await session.TokenAsync(Ct);
        servers.Http.Requests[^1].Body.ShouldBe("grant_type=refresh_token&refresh_token=ref-2");
    }

    [Fact]
    public async Task Session_EndsWhenTheServerSaysSo_NotWhenItIsAway()
    {
        var servers = new Servers { Firebase = Says(Renewed("tok-1", "ref-1")) };
        var session = await servers.SessionAsync();
        servers.Time.Advance(TimeSpan.FromHours(2));

        servers.Firebase = Away;
        (await session.TokenAsync(Ct)).ShouldBe("tok-1");
        session.Ended.ShouldBeFalse();

        servers.Firebase = Fails("USER_DISABLED");
        await session.TokenAsync(Ct);
        session.Ended.ShouldBeTrue();

        var asked = servers.Http.Requests.Count;
        await session.TokenAsync(Ct);
        servers.Http.Requests.Count.ShouldBe(asked); // it stays over, and nobody is asked again
    }

    [Fact]
    public async Task ADatabaseOpenedWithASession_IsThatAccount_AndNeverTakesAnother()
    {
        var servers = new Servers { Firebase = Says(Renewed("tok-1", "ref-1")) };
        var session = await servers.SessionAsync();
        // The same client for both, although it has been in use by now.
        await using var db = new FirebaseDatabase(session, servers.Client, servers.Time);

        db.Uid.ShouldBe("uid-1");
        (await db.SignInAsync(Ct)).ShouldBeTrue();
        await db.GetAsync("rows", Ct);

        servers.Http.Requests.Skip(1).ShouldHaveSingleItem().Uri.ToString()
            .ShouldBe("https://proj-default-rtdb.example.app/rows.json?auth=tok-1");

        // Not after the login is over either, when an anonymous account would be there for the asking.
        servers.Time.Advance(TimeSpan.FromHours(2));
        servers.Firebase = Fails("USER_DISABLED");
        await session.TokenAsync(Ct);
        session.Ended.ShouldBeTrue();
        servers.Firebase = Says(SignedIn.Replace("uid-1", "uid-2"));
        await db.SignInAsync(Ct);
        db.Uid.ShouldBe("uid-1");
        servers.Http.Requests.ShouldNotContain(r => r.Uri.AbsolutePath.EndsWith("accounts:signUp"));
    }
}
