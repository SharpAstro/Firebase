# Changelog

One entry per `VersionMajorMinor`, newest first. Write the entry in the SAME commit as the bump: merging to `main`
publishes, so a consumer on a floating `X.Y.*` pin has no other warning. Say what changed, what is NOT included,
and flag any behaviour change plainly.

## 1.1

Sign-in with a GitHub account, for apps whose users should be the same somebody on every device (pilot first,
SharpAstro/.github#9). Additive: a `FirebaseDatabase` made from a `FirebaseConfig` signs in anonymously as before.

- `FirebaseAuth`: `StartGitHubLoginAsync` (GitHub's device flow: a code the person enters at github.com, no secret in
  the app), `SignInAnonymouslyAsync`, and `ResumeAsync` with the login kept from last time.
- `FirebaseSession`: a signed-in account with its uid, its GitHub number (`GitHubId`), a token that is renewed on
  demand, and the refresh token to keep. The renewal is the one `FirebaseDatabase` had, moved here.
- `new FirebaseDatabase(session)` opens the database as that account, and never takes an anonymous one instead.
- `SignInResult<T>` and `SignInProblem` say why a sign-in came to nothing. A login that is over (`Ended`) and a server
  that cannot be reached (`Unreachable`) are two answers, because only the first is a reason to throw the login away.
- A shared `HttpClient` that already sent a request can now be handed to a `FirebaseDatabase`, if its timeout is
  infinite. It used to throw.

NOT included: Google, Microsoft or Apple as providers, checking a token that somebody else shows (which a relay or a
node has to do), and a place to keep the refresh token: that is the app's credential store.

## 1.0

First release, lifted out of the chess project's `Chess.Net/Cloud` (sebgod/chess), where it has run since
2026-09 against the live database and the emulator.

- `ICloudDatabase`, `FirebaseDatabase`, `FirebaseConfig`: the client as chess shipped it, namespace
  `SharpAstro.Firebase` instead of `Chess.Net.Cloud`. No behaviour change.
- `CloudJson` is now **public** (it was internal to Chess.Net): an app reading and writing its own rows wants the
  same fallback-not-throw readers.
- `InMemoryCloudDatabase` / `InMemoryCloudStore`: chess's test fake (`FakeCloudDatabase` / `FakeCloudStore`),
  made public so every consumer tests against the same leaf-tree model instead of writing its own.
- Unit tests for the client against a fake HTTP handler (sign-in, verbs, URLs, token refresh, event-stream
  folding), which until now only the emulator suite covered.

NOT included: the lobby, invites, presence or any request/answer layer (they stay in the apps until a second one
needs the same shape), and the emulator tests, which test chess's security rules and stay in chess.
