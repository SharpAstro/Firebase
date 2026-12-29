using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace SharpAstro.Firebase;

/// <summary>
/// Signs in to a Firebase project: with a GitHub account, anonymously, or again with the login kept from last
/// time. Each of them ends in a <see cref="FirebaseSession"/>, which a <see cref="FirebaseDatabase"/> is opened
/// with and which gives the token for anything else that takes one. Plain HTTPS like the rest of this library: no
/// SDK, no browser control, and no secret in the app.
/// <para>Keep it for as long as its sessions are used: they renew their tokens through it.</para>
/// </summary>
public sealed class FirebaseAuth : IDisposable
{
    private const string GitHubDeviceCodeUrl = "https://github.com/login/device/code";

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    internal FirebaseConfig Config { get; }
    internal TimeProvider Time { get; }

    /// <param name="http">Shared client, or null to own one. Its timeout is set to infinite, which
    /// <see cref="FirebaseDatabase"/> needs, so that one client can serve both. Every request here has a limit of
    /// its own.</param>
    public FirebaseAuth(FirebaseConfig config, HttpClient? http = null, TimeProvider? time = null)
    {
        Config = config;
        _ownsHttp = http is null;
        _http = WithoutTimeout(http ?? new HttpClient());
        Time = time ?? TimeProvider.System;
    }

    /// <summary>An event stream is an answer that never ends, and a client's own timeout would cut it. Once a
    /// client has sent a request its timeout cannot be set any more, not even to the value it has.</summary>
    internal static HttpClient WithoutTimeout(HttpClient http)
    {
        if (http.Timeout != Timeout.InfiniteTimeSpan) http.Timeout = Timeout.InfiniteTimeSpan;
        return http;
    }

    private string IdentityBase => Config.IsEmulator
        ? $"{Config.EmulatorAuthUrl}/identitytoolkit.googleapis.com/v1"
        : "https://identitytoolkit.googleapis.com/v1";

    private string SecureTokenBase => Config.IsEmulator
        ? $"{Config.EmulatorAuthUrl}/securetoken.googleapis.com/v1"
        : "https://securetoken.googleapis.com/v1";

    // ---- the ways in ------------------------------------------------------------------------

    /// <summary>A new account that is nobody in particular. Every call makes another one;
    /// <see cref="ResumeAsync"/> comes back to the same.</summary>
    public Task<SignInResult<FirebaseSession>> SignInAnonymouslyAsync(CancellationToken ct = default) =>
        SignInAsync("accounts:signUp", """{"returnSecureToken":true}""", ct);

    /// <summary>
    /// Begin a sign-in with a GitHub account. The person enters a short code at github.com, on any device, and
    /// neither a password nor a secret passes through the app (GitHub's device flow). Show them
    /// <see cref="GitHubLogin.UserCode"/> and <see cref="GitHubLogin.Address"/>, then await
    /// <see cref="GitHubLogin.WaitAsync"/>. No scope is asked for: what GitHub hands over may read what is public.
    /// </summary>
    /// <param name="clientId">The client id of a GitHub OAuth app, which is public. The app has the device flow
    /// switched on, and is the one named under the Firebase project's GitHub provider.</param>
    public async Task<SignInResult<GitHubLogin>> StartGitHubLoginAsync(string clientId, CancellationToken ct = default)
    {
        using var answer = await AskAsync(GitHubDeviceCodeUrl, Form(("client_id", clientId)), ct).ConfigureAwait(false);
        if (answer.Problem != SignInProblem.None) return new(null, answer.Problem, answer.Code);

        var deviceCode = CloudJson.StringOr(answer.Root, "device_code");
        var userCode = CloudJson.StringOr(answer.Root, "user_code");
        // An app hands the address to the system to open, so nothing but a web page may come through here.
        if (deviceCode.Length == 0 || userCode.Length == 0
            || !Uri.TryCreate(CloudJson.StringOr(answer.Root, "verification_uri"), UriKind.Absolute, out var address)
            || address.Scheme != Uri.UriSchemeHttps)
        {
            return new(null, SignInProblem.Refused, "an answer without a code to enter");
        }

        return new(new GitHubLogin(this, clientId, deviceCode, userCode, address,
            TimeSpan.FromSeconds(Math.Max(5, CloudJson.IntOr(answer.Root, "interval"))),
            Time.GetUtcNow() + TimeSpan.FromSeconds(CloudJson.IntOr(answer.Root, "expires_in", 900))));
    }

    /// <summary>Come back as the account whose <see cref="FirebaseSession.RefreshToken"/> was kept.</summary>
    public async Task<SignInResult<FirebaseSession>> ResumeAsync(string refreshToken, CancellationToken ct = default) =>
        Session(await RenewAsync(refreshToken, ct).ConfigureAwait(false));

    // ---- what they share --------------------------------------------------------------------

    /// <summary>The last step of a GitHub login. Firebase asks GitHub itself whose token this is.</summary>
    internal Task<SignInResult<FirebaseSession>> SignInWithGitHubAsync(string accessToken, CancellationToken ct)
    {
        var credential = CloudJson.Quote($"access_token={Uri.EscapeDataString(accessToken)}&providerId=github.com");
        // The address is a required field from the browser's way of signing in. Nothing is sent there.
        return SignInAsync("accounts:signInWithIdp",
            $$"""{"postBody":{{credential}},"requestUri":"http://localhost","returnSecureToken":true}""", ct);
    }

    private async Task<SignInResult<FirebaseSession>> SignInAsync(string method, string json, CancellationToken ct)
    {
        using var answer = await AskAsync($"{IdentityBase}/{method}?key={Uri.EscapeDataString(Config.ApiKey)}",
            new StringContent(json, Encoding.UTF8, "application/json"), ct).ConfigureAwait(false);
        return Session(Tokens(answer, "localId", "idToken", "refreshToken", "expiresIn"));
    }

    /// <summary>A new token for <paramref name="refreshToken"/>.</summary>
    internal async Task<SignInResult<FirebaseTokens>> RenewAsync(string refreshToken, CancellationToken ct)
    {
        using var answer = await AskAsync($"{SecureTokenBase}/token?key={Uri.EscapeDataString(Config.ApiKey)}",
            Form(("grant_type", "refresh_token"), ("refresh_token", refreshToken)), ct).ConfigureAwait(false);

        // The codes that are about the login itself. Any other refusal is about the app's set-up, and throwing a
        // good login away for that would cost the person another one.
        return answer.Code is "TOKEN_EXPIRED" or "USER_DISABLED" or "USER_NOT_FOUND" or "INVALID_REFRESH_TOKEN"
            or "MISSING_REFRESH_TOKEN"
            ? new(null, SignInProblem.Ended, answer.Code)
            : Tokens(answer, "user_id", "id_token", "refresh_token", "expires_in", refreshToken);
    }

    private SignInResult<FirebaseTokens> Tokens(Answer answer, string uid, string idToken, string refreshToken,
        string expiresIn, string keptRefreshToken = "")
    {
        if (answer.Problem != SignInProblem.None) return new(null, answer.Problem, answer.Code);

        var token = CloudJson.StringOr(answer.Root, idToken);
        if (token.Length == 0) return new(null, SignInProblem.Refused, "an answer without a token");

        var seconds = int.TryParse(CloudJson.StringOr(answer.Root, expiresIn), out var s) ? s : 3600;
        return new(new FirebaseTokens(CloudJson.StringOr(answer.Root, uid), token,
            CloudJson.StringOr(answer.Root, refreshToken, keptRefreshToken),
            Time.GetUtcNow() + TimeSpan.FromSeconds(seconds)));
    }

    private SignInResult<FirebaseSession> Session(SignInResult<FirebaseTokens> tokens) => tokens switch
    {
        { Ok: false } => new(null, tokens.Problem, tokens.Detail),
        { Value.Uid.Length: 0 } => new(null, SignInProblem.Refused, "an answer without an account"),
        _ => new(new FirebaseSession(this, tokens.Value)),
    };

    internal static FormUrlEncodedContent Form(params (string Name, string Value)[] fields) =>
        new(fields.Select(f => KeyValuePair.Create(f.Name, f.Value)));

    /// <summary>Put one question to a sign-in server. Its answer is read whatever the status is, because a refusal
    /// carries its reason. Only the caller's own cancelling throws.</summary>
    internal async Task<Answer> AskAsync(string url, HttpContent question, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(RequestTimeout);

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = question };
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json")); // GitHub's default is a form

            using var res = await _http.SendAsync(req, limit.Token).ConfigureAwait(false);
            var body = CloudJson.TryParse(await res.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false));
            var code = body is null ? "" : CodeIn(body.RootElement);

            var problem = res switch
            {
                { StatusCode: HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError }
                    => SignInProblem.Unreachable,
                { IsSuccessStatusCode: false } => SignInProblem.Refused,
                _ when code.Length > 0 => SignInProblem.Refused,
                // A success that is not JSON does not come from the server that was asked, but from something in between.
                _ when body is null => SignInProblem.Unreachable,
                _ => SignInProblem.None,
            };
            if (problem != SignInProblem.None && code.Length == 0) code = $"HTTP {(int)res.StatusCode}";
            return new Answer(problem, code, body);
        }
        catch (Exception e) when (e is HttpRequestException or IOException
                                  || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return new Answer(SignInProblem.Unreachable, "no answer", null);
        }
    }

    /// <summary>The server's own code for what went wrong, "" when nothing did. GitHub writes
    /// <c>"error":"slow_down"</c>, with status 200. Google writes <c>"error":{"message":"INVALID_IDP_RESPONSE :
    /// ..."}</c>, and what follows the colon can quote the credential it was sent, so it is cut off here.</summary>
    private static string CodeIn(JsonElement root)
    {
        var code = CloudJson.StringOr(root, "error", CloudJson.StringOr(CloudJson.Child(root, "error"), "message"));
        var end = code.IndexOf(" : ", StringComparison.Ordinal);
        return end < 0 ? code : code[..end];
    }

    /// <summary>What a sign-in server answered: its fields, or the problem and the code it gives for it.</summary>
    internal sealed class Answer(SignInProblem problem, string code, JsonDocument? body) : IDisposable
    {
        public SignInProblem Problem => problem;
        public string Code => code;
        public JsonElement Root => body?.RootElement ?? default;
        public void Dispose() => body?.Dispose();
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
