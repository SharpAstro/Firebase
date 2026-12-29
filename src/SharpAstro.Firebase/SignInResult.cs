using System.Diagnostics.CodeAnalysis;

namespace SharpAstro.Firebase;

/// <summary>Why a sign-in came to nothing.</summary>
public enum SignInProblem
{
    /// <summary>It did not: there is a value.</summary>
    None,

    /// <summary>No answer: no network, or a server that is away or busy. Nothing is lost, try again later.</summary>
    Unreachable,

    /// <summary>The server said no, and <see cref="SignInResult{T}.Detail"/> names why: a provider that is switched
    /// off, a key that may not be used from here, an account that was disabled. A stored login is not the trouble,
    /// so keep it.</summary>
    Refused,

    /// <summary>The person pressed Cancel at GitHub.</summary>
    Declined,

    /// <summary>Nobody entered the code in time. Start again for a new one.</summary>
    Expired,

    /// <summary>The stored login is over: its account was deleted or disabled. Forget it and sign in anew.</summary>
    Ended,
}

/// <summary>What a step of a sign-in came to: a value, or why there is none. The two reasons a caller must not
/// mix up are <see cref="SignInProblem.Unreachable"/> and <see cref="SignInProblem.Ended"/>: only the second one
/// is a reason to throw a stored login away.</summary>
/// <param name="Detail">The server's own code for the problem, such as <c>OPERATION_NOT_ALLOWED</c>, or a few words
/// where it gave none. For a log or a person. Never a token.</param>
public readonly record struct SignInResult<T>(T? Value, SignInProblem Problem = SignInProblem.None, string Detail = "")
    where T : class
{
    [MemberNotNullWhen(true, nameof(Value))]
    public bool Ok => Value is not null;
}
