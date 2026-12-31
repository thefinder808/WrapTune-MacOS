namespace WrapTuneMacOS.Signing;

/// <summary>Outcome of a payload-signing run.</summary>
/// <param name="Success">True if every targeted file is now signed (or was already signed).</param>
/// <param name="Error">A human-readable message when not successful.</param>
public sealed record SignResult(bool Success, string? Error)
{
    /// <summary>What the run did, on success. "Success" alone can't tell a file signed
    /// just now from one that was skipped because it already had a signature.</summary>
    public SignSummary? Summary { get; init; }

    public static SignResult Ok() => new(true, null);
    public static SignResult Fail(string error) => new(false, error);
}

/// <summary>How the setup file ended up.</summary>
public enum SetupSignature
{
    /// <summary>Signed by this run.</summary>
    Signed,
    /// <summary>Left alone: it already had a signature.</summary>
    AlreadySigned,
    /// <summary>Not a type that can be signed (.cmd/.bat).</summary>
    NotSignable,
}

/// <param name="Setup">What happened to the setup file.</param>
/// <param name="SignedCount">Files signed by this run, the setup file included.</param>
/// <param name="Unconfirmed">Names of the files whose existing signature is broken or
/// can't be checked. Never the setup file: that stops the run.</param>
/// <param name="Timestamped">The new signatures carry a timestamp.</param>
public sealed record SignSummary(SetupSignature Setup, int SignedCount, IReadOnlyList<string> Unconfirmed, bool Timestamped);
