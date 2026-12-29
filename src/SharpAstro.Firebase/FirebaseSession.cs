using System.Buffers.Text;
using System.Text;
using System.Text.Json;

namespace SharpAstro.Firebase;

/// <summary>
/// An account that is signed in to a Firebase project: the uid the project's rules are written against, and a
/// token that proves it. The token lasts an hour and is renewed here on demand, which is not optional: a client of
/// a relay sits idle for hours by design (a chess correspondence game, a rig waiting for dark), so the interesting
/// case is always the one where the token ran out long before anyone next touched it.
/// </summary>
public sealed class FirebaseSession
{
    // Refresh this far ahead of expiry: far enough that a request in flight is never the one to
    // discover the token died, near enough not to churn tokens on an idle app.
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);

    private readonly FirebaseAuth _auth;
    private readonly SemaphoreSlim _renewing = new(1, 1);
    private volatile FirebaseTokens _tokens;
    private volatile bool _ended;

    internal FirebaseSession(FirebaseAuth auth, FirebaseTokens tokens)
    {
        _auth = auth;
        _tokens = tokens;
        Uid = tokens.Uid;
        GitHubId = GitHubIdIn(tokens.IdToken);
    }

    internal FirebaseConfig Config => _auth.Config;

    /// <summary>The account in this project. A GitHub account always gets the same one.</summary>
    public string Uid { get; }

    /// <summary>The number of the GitHub account, as Firebase confirmed it with GitHub, or "" for an account of
    /// another kind. The number stays when a GitHub account is renamed, and its name can then go to somebody else,
    /// so compare this one.</summary>
    public string GitHubId { get; }

    /// <summary>
    /// The login itself, for <see cref="FirebaseAuth.ResumeAsync"/>. Whoever has it is this account, for as long as
    /// the account exists and is not disabled, so it belongs in the system's credential store and in no log. Taking
    /// the app's access away at GitHub does not end it: Firebase asks GitHub at the sign-in and not again.
    /// </summary>
    public string RefreshToken => _tokens.RefreshToken;

    /// <summary>Raised with the new <see cref="RefreshToken"/> when a renewal brought one, on whatever thread that
    /// ended. Store it in place of the old one.</summary>
    public event Action<string>? RefreshTokenChanged;

    /// <summary>True once the server said that this login is over, which is when its account was deleted or
    /// disabled. A server that cannot be reached does not end it.</summary>
    public bool Ended => _ended;

    /// <summary>A token good for the next few minutes, renewed first if it is not. When it cannot be renewed this is
    /// the last one, and whoever it is shown to refuses it once it has run out.</summary>
    public async Task<string> TokenAsync(CancellationToken ct = default)
    {
        if (IsFresh || !CanRenew) return _tokens.IdToken;

        string? changed = null;
        await _renewing.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Another caller may have renewed it while we queued on the gate.
            if (IsFresh || !CanRenew) return _tokens.IdToken;

            var renewed = await _auth.RenewAsync(_tokens.RefreshToken, ct).ConfigureAwait(false);
            if (renewed.Ok)
            {
                if (renewed.Value.RefreshToken != _tokens.RefreshToken) changed = renewed.Value.RefreshToken;
                _tokens = renewed.Value;
            }
            else if (renewed.Problem == SignInProblem.Ended)
            {
                _ended = true;
            }
        }
        finally
        {
            _renewing.Release();
        }

        if (changed is not null)
        {
            try { RefreshTokenChanged?.Invoke(changed); }
            catch { /* a handler that throws must not take the request down with it */ }
        }
        return _tokens.IdToken;
    }

    private bool IsFresh => _auth.Time.GetUtcNow() + RefreshMargin < _tokens.ExpiresAt;

    private bool CanRenew => !_ended && _tokens.RefreshToken.Length > 0;

    /// <summary>The account's GitHub number out of the token's claims. Read without checking the signature: the token
    /// came straight from Google. Whoever is SHOWN a token has to check it.</summary>
    private static string GitHubIdIn(string idToken)
    {
        var parts = idToken.Split('.');
        if (parts.Length != 3) return "";

        string claims;
        try { claims = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(parts[1])); }
        catch (FormatException) { return ""; }

        using var doc = CloudJson.TryParse(claims);
        var identities = CloudJson.Child(CloudJson.Child(doc?.RootElement ?? default, "firebase"), "identities");
        var ids = CloudJson.Child(identities, "github.com");
        return ids.ValueKind == JsonValueKind.Array && ids.GetArrayLength() > 0 && ids[0].ValueKind == JsonValueKind.String
            ? ids[0].GetString() ?? ""
            : "";
    }
}

/// <summary>What Firebase hands out for a signed-in account. A plain class and not a record, whose <c>ToString</c>
/// would print the tokens into a log.</summary>
internal sealed class FirebaseTokens(string uid, string idToken, string refreshToken, DateTimeOffset expiresAt)
{
    public string Uid => uid;
    public string IdToken => idToken;
    public string RefreshToken => refreshToken;
    public DateTimeOffset ExpiresAt => expiresAt;
}
