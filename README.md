# SharpAstro.Firebase

A Firebase **Realtime Database** client for .NET with **no SDK and no package dependencies**, AOT and trim clean.
Plus an in-memory database that behaves like the real one, for testing an app's cloud logic with no cloud.

Lifted out of the chess project's correspondence play (`sebgod/chess`, `Chess.Net/Cloud`), where it has carried
games between the browser and native clients since 2026-09. It is the shared plumbing for reaching an app from
outside its LAN through a relay both ends dial out to (SharpAstro/.github#9): tianwen's rig control from the
website (SharpAstro/tianwen#1815) and pilot's remote nodes (SharpAstro/pilot#774) build on it.

## What is in it

| Type | What it is |
|---|---|
| `ICloudDatabase` | Read, write, merge, remove and watch a path. Values are raw JSON. |
| `FirebaseDatabase` | The real one: REST (`path.json`), a server-sent-event stream (`Accept: text/event-stream`) folded into whole values, silent reconnect with backoff. Signs in anonymously, or is opened with a `FirebaseSession`. |
| `FirebaseAuth` | The ways in to a project: with a GitHub account, anonymously, or again with the login kept from last time. |
| `FirebaseSession` | A signed-in account: its uid, its GitHub number, and a token that is renewed before it runs out. |
| `FirebaseConfig` | Parses the Firebase web config JSON. Absent or partial config is `null`, never a throw. Takes `apiKeyNative` over `apiKey`, and an `emulator` block. |
| `CloudJson` | Fallback-not-throw readers over `JsonDocument`, and the two folds the event stream uses. |
| `InMemoryCloudDatabase` / `InMemoryCloudStore` | An in-memory database that stores a **leaf tree** like RTDB: an empty object does not exist, a path with no leaves reads null, a set replaces a subtree. Synchronous delivery, a `Refuse` hook standing in for the rules, server timestamps from a `TimeProvider`. |

What is **not** in it: any app's schema or rules, a lobby or invite handshake, presence, encryption. Those belong
to the app, or to a later layer once a second app needs the same one.

## Use

```csharp
var config = FirebaseConfig.TryParse(json);       // null: no cloud, carry on without it
if (config is null) return;

await using var db = new FirebaseDatabase(config);
if (!await db.SignInAsync()) return;              // false: no cloud right now, never an exception

await db.SetAsync($"rows/{db.Uid}", """{"hello":"world"}""");
using var watch = db.Watch("rows", json => Console.WriteLine(json));   // current value first, then every change
```

## Signing in with GitHub

For an app whose users should be somebody, and the same somebody on every device. The person enters a short code
at github.com, on whatever device they like (GitHub's device flow), so there is no redirect, no password in the app
and no secret either: the client id is public.

```csharp
using var auth = new FirebaseAuth(config);

// At every start: the login from last time, if there is one.
var stored = ReadFromTheVault();
var signedIn = stored is null ? default : await auth.ResumeAsync(stored);

// The first time, and when the stored one is over.
if (stored is null || signedIn.Problem == SignInProblem.Ended)
{
    var login = await auth.StartGitHubLoginAsync("the OAuth app's client id");
    if (!login.Ok) return;                                // login.Problem and login.Detail say why
    Show($"Enter {login.Value.UserCode} at {login.Value.Address}");
    signedIn = await login.Value.WaitAsync();             // until they did, said no, or 15 minutes are over
}

if (!signedIn.Ok) return;                                 // no network, for one: keep the login, try again later
Store(signedIn.Value.RefreshToken);                       // and again on RefreshTokenChanged
await using var db = new FirebaseDatabase(signedIn.Value);
```

What has to be set up once: a GitHub OAuth app with **Enable Device Flow** ticked, and the GitHub provider switched
on in the Firebase project with that app's id and secret. The secret stays there.

What to know about it:

- **The refresh token is the login.** Whoever has it is that account, so it goes into the system's credential store.
  Firebase ends it when the account is deleted or disabled there. Taking the app's access away **at GitHub does not
  end it**, because Firebase asks GitHub at the sign-in and not again.
- **Only `Ended` is a reason to throw a stored login away.** Without a network the answer is `Unreachable`, and a key
  or a provider that is set up wrongly is `Refused`. The login is as good as before in both cases.
- **`GitHubId` is the account's number**, which stays when the account is renamed. Compare that, never the name.
- **An account is not a device.** A person can be talked into entering somebody else's code (RFC 8628, 5.4). Let the
  account decide what can be found, and something the two devices agreed on in person what may be commanded.
- **No scope is asked for**, and GitHub's token is used for the one step and forgotten.
- **Not for a web page.** GitHub's two addresses for this send no CORS header, so a browser will not let a page call
  them. A page signs in through Firebase's JavaScript SDK.

## The contract, in short

- **Absent and refused are one answer** (`null`), because a caller does the same thing about both.
- **A write the rules refuse is `false`**, a legitimate outcome rather than a failure.
- **Network trouble is never "gone".** A dropped stream backs off and reconnects without telling the caller; only
  the server saying null, or refusing the read, delivers null.
- **An id token lasts an hour** and is refreshed five minutes before it runs out.

## Two API keys, one config

A browser key restricted by HTTP referrer refuses every native client, because `HttpClient` sends no `Referer`
(measured: 403). So a native front end needs its own key. Put it in the same config as `apiKeyNative`; this client
prefers it and falls back to `apiKey`.

## Spark, not Blaze

Run the project on the free **Spark** plan with **no billing account**: over a limit, Spark refuses service
instead of invoicing, and for a write endpoint on the open internet that is the whole risk model. One project per
app. Provisioning and the audit live in SharpAstro/cloud-ops.

## Build

```bash
dotnet build SharpAstro.Firebase.slnx -c Release
dotnet test --project src/SharpAstro.Firebase.Tests -c Release --no-build
```

MIT licensed.
