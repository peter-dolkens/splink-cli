namespace SpLink.Protocol;

/// <summary>
/// The session's own view of whether it is working, built from in-memory state only, so asking
/// never touches the link and answers at once even while a read is stuck.
/// <para>
/// <see cref="Wedged"/> is the one that matters to a watchdog: it is true only when splink itself
/// has stopped making progress (the session lock held past its limit, or requests arriving with no
/// read completing for <see cref="StallLimitSeconds"/> while the failures are not plain connection
/// errors). An unreachable SP PRO is <c>degraded</c>, not wedged: restarting the process cannot
/// bring a 4G link or a tunnel back.
/// </para>
/// </summary>
public sealed record SpProHealth(
    string Status,
    bool Wedged,
    string? Reason,
    bool Connected,
    DateTimeOffset StartedAt,
    DateTimeOffset? LastSuccessAt,
    DateTimeOffset? LastFastSuccessAt,
    DateTimeOffset? LastFullSuccessAt,
    DateTimeOffset? LastAttemptAt,
    DateTimeOffset? LastFailureAt,
    string? LastError,
    bool LastFailureWasConnectionError,
    int ConsecutiveFailures,
    DateTimeOffset? LastRequestAt,
    bool RequestsArriving,
    double? FastUnansweredSeconds,
    double? FullUnansweredSeconds,
    string? LockHolder,
    double? LockHeldSeconds,
    double? LockStalledSeconds,
    long LinkResets,
    long DeadlineTimeouts,
    double RoundTripTimeoutSeconds,
    double LockLimitSeconds,
    double StallLimitSeconds);
