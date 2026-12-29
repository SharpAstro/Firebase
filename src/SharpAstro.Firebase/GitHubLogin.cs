namespace SharpAstro.Firebase;

/// <summary>
/// A sign-in that waits for its person (<see cref="FirebaseAuth.StartGitHubLoginAsync"/>): the code they enter,
/// where they enter it, and the wait for it.
/// </summary>
public sealed class GitHubLogin
{
    private const string TokenUrl = "https://github.com/login/oauth/access_token";
    private const string DeviceGrant = "urn:ietf:params:oauth:grant-type:device_code";

    private readonly FirebaseAuth _auth;
    private readonly string _clientId;
    private readonly string _deviceCode;
    private TimeSpan _interval;
    private string _accessToken = "";

    internal GitHubLogin(FirebaseAuth auth, string clientId, string deviceCode, string userCode, Uri address,
        TimeSpan interval, DateTimeOffset expiresAt)
    {
        _auth = auth;
        _clientId = clientId;
        _deviceCode = deviceCode;
        _interval = interval;
        UserCode = userCode;
        Address = address;
        ExpiresAt = expiresAt;
    }

    /// <summary>What the person enters: eight characters with a hyphen in the middle.</summary>
    public string UserCode { get; }

    /// <summary>Where they enter it: GitHub's page for this, always https.</summary>
    public Uri Address { get; }

    /// <summary>Until when the code can be entered, about 15 minutes from the start.</summary>
    public DateTimeOffset ExpiresAt { get; }

    /// <summary>
    /// Wait for the person, then sign in to Firebase with the account they chose. A network that is away while
    /// they are at it is waited out. <see cref="SignInProblem.Unreachable"/> therefore means that GitHub said yes
    /// and Firebase did not answer: call this again, and nobody has to enter another code. GitHub's token serves
    /// this one step and is not kept or handed out.
    /// </summary>
    public async Task<SignInResult<FirebaseSession>> WaitAsync(CancellationToken ct = default)
    {
        while (_accessToken.Length == 0)
        {
            if (_auth.Time.GetUtcNow() >= ExpiresAt) return new(null, SignInProblem.Expired, "expired_token");
            await Task.Delay(_interval, _auth.Time, ct).ConfigureAwait(false);

            using var answer = await _auth.AskAsync(TokenUrl, FirebaseAuth.Form(
                ("client_id", _clientId), ("device_code", _deviceCode), ("grant_type", DeviceGrant)), ct).ConfigureAwait(false);

            switch (answer)
            {
                case { Problem: SignInProblem.None }:
                    _accessToken = CloudJson.StringOr(answer.Root, "access_token");
                    if (_accessToken.Length == 0) return new(null, SignInProblem.Refused, "an answer without a token");
                    break;

                case { Code: "authorization_pending" }:
                    break;

                // Asked too fast, or no answer: from here on less often (RFC 8628, 3.5). GitHub names the new interval.
                case { Code: "slow_down" } or { Problem: SignInProblem.Unreachable }:
                    _interval += TimeSpan.FromSeconds(5);
                    if (TimeSpan.FromSeconds(CloudJson.IntOr(answer.Root, "interval")) is var asked && asked > _interval)
                        _interval = asked;
                    break;

                case { Code: "access_denied" }:
                    return new(null, SignInProblem.Declined, answer.Code);

                case { Code: "expired_token" }:
                    return new(null, SignInProblem.Expired, answer.Code);

                default:
                    return new(null, SignInProblem.Refused, answer.Code);
            }
        }

        var signedIn = await _auth.SignInWithGitHubAsync(_accessToken, ct).ConfigureAwait(false);
        if (signedIn.Problem != SignInProblem.Unreachable) _accessToken = "";
        return signedIn;
    }
}
