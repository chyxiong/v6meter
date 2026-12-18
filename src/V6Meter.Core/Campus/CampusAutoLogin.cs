namespace V6Meter.Core.Campus;

public enum AttemptResult
{
    /// <summary>IPv4 internet already worked; nothing was sent.</summary>
    AlreadyOnline,
    LoggedIn,
    /// <summary>No campus network could be verified unambiguously.</summary>
    NoCampus,
    WrongCredentials,
    Blocked,
    /// <summary>Logged in (or tried) but still offline.</summary>
    Failed,
    /// <summary>
    /// Every reachable gateway already shows us logged in, yet there is no internet (the nightly cut-off, no
    /// balance): nothing was sent, since posting a login to a gateway we are on may disturb that session.
    /// </summary>
    LoggedInButOffline,
}

/// <param name="Gateway">The gateway that got us online, for <see cref="AttemptResult.LoggedIn"/>.</param>
public sealed record LoginAttempt(AttemptResult Result, string? Gateway = null, string? Message = null);

public enum AutoLoginState
{
    /// <summary>No account saved, or the feature is off.</summary>
    Off,
    /// <summary>Started, nothing checked yet.</summary>
    Starting,
    /// <summary>IPv4 internet works (logged in, by us or anyone else).</summary>
    Online,
    /// <summary>Waiting for a verified campus adapter.</summary>
    NoCampus,
    /// <summary>Not on campus for a while: stopped until the network changes.</summary>
    GaveUp,
    /// <summary>On campus but the last login attempt did not get us online; retrying with backoff.</summary>
    Retrying,
    /// <summary>Account suspended / over its limit: retried only at the longest interval.</summary>
    Blocked,
    /// <summary>Wrong account or password: stopped until the account is edited.</summary>
    WrongCredentials,
}

/// <summary>
/// Keeps this computer logged in to the campus network. Each <see cref="StepAsync"/> checks once and says
/// how long to wait before the next check; <see cref="RunAsync"/> loops over it and wakes early on a network
/// change. The rules:
/// - "Online" is decided by an IPv4 connectivity probe, not by a gateway's status page: login state is per
///   gateway, so a page without usage data does not mean "not logged in".
/// - Log in on the gateway the probe was redirected to; without a redirect, only on gateways we are not
///   already logged in on.
/// - No gateway reachable: back off (2 s … 5 min), and give up after 10 minutes until the network changes.
/// - Wrong password: stop at once (repeated failures could lock the account) until the account is edited.
/// - Online: check again every 5 minutes (the campus logs everyone out at night).
/// </summary>
public sealed class CampusAutoLogin
{
    public static readonly TimeSpan GiveUpAfter = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan OnlineCheckInterval = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan NetworkSettleDelay = TimeSpan.FromSeconds(3);

    private readonly Func<CampusAccount, CancellationToken, Task<LoginAttempt>> _attempt;
    private readonly Func<DateTime> _now;
    private readonly Func<double> _random;
    private readonly object _lock = new();
    private CampusAccount? _account;
    private DateTime? _noCampusSince;
    private int _failures;
    private readonly SemaphoreSlim _wake = new(0, 1);
    private long _settleUntil;

    // One check-and-login at a time, whether from the loop or the button: two concurrent ones could both see
    // "offline" and both post, the second to a gateway the first just logged in on.
    private readonly SemaphoreSlim _attemptGate = new(1, 1);

    // The button and background loop share one account/network generation and its last result.
    // Never keep a manual-only password to compare attempts.
    private CancellationTokenSource _context = new();
    private LoginAttempt? _lastAttempt;
    private DateTime _blockedUntil;

    public CampusAutoLogin(ICampusNetwork net, Func<DateTime>? now = null, Func<double>? random = null)
        : this((account, ct) => AttemptAsync(net, account, ct), now, random) { }

    internal CampusAutoLogin(Func<CampusAccount, CancellationToken, Task<LoginAttempt>> attempt,
        Func<DateTime>? now = null, Func<double>? random = null)
    {
        _attempt = attempt;
        _now = now ?? (() => DateTime.UtcNow);
        _random = random ?? Random.Shared.NextDouble;
    }

    public AutoLoginState State { get; private set; } = AutoLoginState.Off;

    /// <summary>Shown to the user for the failure states (Chinese).</summary>
    public string? Message { get; private set; }

    /// <summary>Gateway the last successful login went through.</summary>
    public string? LoggedInVia { get; private set; }

    /// <summary>Raised whenever <see cref="State"/> or <see cref="Message"/> changes.</summary>
    public event Action? Changed;

    /// <summary>Raised (on the loop's thread) after this class logged the computer in.</summary>
    public event Action<string>? LoggedIn;

    /// <summary>The account to log in with; null turns the feature off. Setting it starts over at once.</summary>
    public CampusAccount? Account
    {
        get { lock (_lock) return _account; }
        set => Reset(networkChanged: false, account: value);
    }

    /// <summary>Network came up, changed or the computer resumed: start a fresh 10-minute window soon.</summary>
    public void NetworkChanged() => Reset(networkChanged: true);

    private void Reset(bool networkChanged, CampusAccount? account = null)
    {
        CancellationTokenSource old;
        lock (_lock)
        {
            old = _context;
            _context = new();
            if (!networkChanged)
            {
                _account = account;
                _blockedUntil = default;
            }
            _lastAttempt = null;
            LoggedInVia = null;
            _failures = 0;
            _noCampusSince = null;
            _settleUntil = networkChanged ? Environment.TickCount64 + (long)NetworkSettleDelay.TotalMilliseconds : 0;
            if (!networkChanged || State is not (AutoLoginState.WrongCredentials or AutoLoginState.Blocked))
                Set(_account == null ? AutoLoginState.Off : AutoLoginState.Starting, null);
            if (_wake.CurrentCount == 0)
                _wake.Release();
        }
        old.Cancel();
        old.Dispose();
    }

    /// <summary>One check (and login if needed). Returns the delay before the next one, or null to wait for a change.</summary>
    public async Task<TimeSpan?> StepAsync(CancellationToken ct)
    {
        CampusAccount account;
        CancellationToken context;
        lock (_lock)
        {
            if (_account == null) return null;
            (account, context) = (_account, _context.Token);
        }

        LoginAttempt attempt;
        try
        {
            attempt = await ExclusiveAttemptAsync(account, context, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return TimeSpan.Zero;
        }
        lock (_lock)
        {
            if (context != _context.Token) return TimeSpan.Zero;
            // A manual attempt could already have published a more recent terminal result.
            if (_lastAttempt is { Result: AttemptResult.Blocked or AttemptResult.WrongCredentials })
                attempt = _lastAttempt;
            return ApplyResult(attempt);
        }
    }

    private TimeSpan? ApplyResult(LoginAttempt attempt)
    {
        switch (attempt.Result)
        {
            case AttemptResult.AlreadyOnline:
                return Online();
            case AttemptResult.LoggedIn:
                LoggedInVia = attempt.Gateway;
                var next = Online();
                LoggedIn?.Invoke(attempt.Gateway!);
                return next;
            case AttemptResult.NoCampus:
                var now = _now();
                _noCampusSince ??= now;
                if (now - _noCampusSince.Value >= GiveUpAfter)
                {
                    Set(AutoLoginState.GaveUp, "超过 10 分钟没连上校园网，暂停自动登录；网络变化时会再试");
                    return null;
                }
                Set(AutoLoginState.NoCampus, attempt.Message);
                return NextBackoff();
            case AttemptResult.WrongCredentials:
                return null;
            case AttemptResult.Blocked:
                var remaining = _blockedUntil - _now();
                return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
            default:
                Set(AutoLoginState.Retrying, attempt.Message);
                return NextBackoff();
        }
    }

    /// <summary>
    /// A button click concurrent with the loop shares the outcome, including a rejected password.
    /// </summary>
    public Task<LoginAttempt> LoginNowAsync(CampusAccount account, CancellationToken ct)
    {
        CancellationToken context;
        lock (_lock) context = _context.Token;
        return ExclusiveAttemptAsync(account, context, ct);
    }

    private async Task<LoginAttempt> ExclusiveAttemptAsync(CampusAccount account, CancellationToken context, CancellationToken ct)
    {
        LoginAttempt? seen;
        lock (_lock) seen = _lastAttempt;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, context);
        await _attemptGate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            lock (_lock)
            {
                if (context != _context.Token) throw new OperationCanceledException();
                if (_account == account)
                {
                    if (State == AutoLoginState.WrongCredentials)
                        return new(AttemptResult.WrongCredentials, Message: Message);
                    if (State == AutoLoginState.Blocked && _now() < _blockedUntil)
                        return new(AttemptResult.Blocked, Message: Message);
                    if (_lastAttempt is { } last && !ReferenceEquals(last, seen))
                        return last.Result == AttemptResult.LoggedIn ? new(AttemptResult.AlreadyOnline) : last;
                }
            }
            var result = await _attempt(account, linked.Token).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            lock (_lock)
            {
                if (context != _context.Token) throw new OperationCanceledException();
                if (_account == account)
                {
                    _lastAttempt = result;
                    // A successful check or a reachable gateway breaks the streak, even on a manual check.
                    if (result.Result != AttemptResult.NoCampus)
                        _noCampusSince = null;
                    // Publish terminal errors before releasing the gate, whichever caller got it first.
                    if (result.Result == AttemptResult.WrongCredentials)
                        Set(AutoLoginState.WrongCredentials, result.Message);
                    if (result.Result == AttemptResult.Blocked)
                    {
                        _blockedUntil = _now() + CampusLogin.MaxRetry;
                        Set(AutoLoginState.Blocked, result.Message);
                    }
                }
                return result;
            }
        }
        finally { _attemptGate.Release(); }
    }

    /// <summary>
    /// One check-and-login, shared by the auto-login loop and the "登录校园网" button. Which gateway to log in on:
    /// 1. The gateway the probe was redirected to. When not logged in, the campus network redirects any web
    ///    request to the gateway in charge of the current network, so that one alone is used.
    /// 2. Without a recognisable redirect: the reachable gateways we are NOT already logged in on (their status
    ///    pages are read first; posting a login to a gateway we are on may disturb that session). Logged in on
    ///    3.3 yet offline means this area belongs to 2.2, so only 2.2 is tried. If we are logged in on every
    ///    reachable gateway, nothing is sent (<see cref="AttemptResult.LoggedInButOffline"/>).
    /// After each login the probe is repeated, and the first gateway that gets us online wins. A wrong password stops at once.
    /// </summary>
    public static Task<LoginAttempt> AttemptAsync(ICampusNetwork net, CampusAccount account, CancellationToken ct)
        => AttemptAsync(net, account, ct, null, null);

    internal static async Task<LoginAttempt> AttemptAsync(ICampusNetwork net, CampusAccount account, CancellationToken ct,
        IReadOnlyList<GatewayState>? verified, Func<Task<bool>>? stillCurrent)
    {
        ct.ThrowIfCancellationRequested();
        var probe = await net.ProbeAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (probe.Online)
            return new(AttemptResult.AlreadyOnline);

        var gateways = verified ?? await net.CheckGatewaysAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (gateways.Count == 0)
            return new(AttemptResult.NoCampus, Message: "还没连上校园网");

        IReadOnlyList<string> targets;
        if (probe.RedirectGateway is { } redirect && gateways.Any(s => s.Gateway == redirect))
        {
            targets = [redirect];
        }
        else
        {
            targets = gateways.Where(s => !s.LoggedIn).Select(s => s.Gateway).ToList();
            if (targets.Count == 0)
                return new(AttemptResult.LoggedInButOffline, Message: "已经登录，但还是上不了外网（可能是断网时段或欠费）");
        }
        LoginReply? last = null;
        foreach (var gateway in targets)
        {
            if (stillCurrent != null && !await stillCurrent().ConfigureAwait(false))
                return new(AttemptResult.NoCampus, Message: "网络已变化，请重新检测校园网");
            ct.ThrowIfCancellationRequested();
            var reply = await net.LoginAsync(gateway, account, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (reply.Outcome == LoginOutcome.WrongCredentials)
                return new(AttemptResult.WrongCredentials, gateway, reply.Message ?? "账号或密码不对");
            if (reply.Outcome == LoginOutcome.Blocked)
                return new(AttemptResult.Blocked, gateway, reply.Message);
            last = reply;
            if ((await net.ProbeAsync(ct).ConfigureAwait(false)).Online)
                return new(AttemptResult.LoggedIn, gateway);
        }
        return new(AttemptResult.Failed, Message: last?.Message is { Length: > 0 } m ? m : "登录后仍然上不了网");
    }

    /// <summary>Runs until cancelled. Exceptions from one step count as a failed attempt.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            // Signals before this check are already accounted for. Changes during the check
            // leave their signal pending so a long backoff cannot swallow them.
            long settle;
            lock (_lock)
            {
                _wake.Wait(0);
                settle = _settleUntil - Environment.TickCount64;
            }
            if (settle > 0)
            {
                await _wake.WaitAsync(TimeSpan.FromMilliseconds(settle), ct).ConfigureAwait(false);
                continue;
            }
            TimeSpan? next;
            try
            {
                next = await StepAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                System.Diagnostics.Trace.TraceError($"v6meter auto-login step failed: {ex}");
                next = NextBackoff();
            }
            await _wake.WaitAsync(next ?? Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
        }
    }

    private TimeSpan Online()
    {
        _failures = 0;
        Set(AutoLoginState.Online, null);
        return OnlineCheckInterval;
    }

    private TimeSpan NextBackoff()
    {
        int failures;
        lock (_lock)
            failures = ++_failures;
        return CampusLogin.Backoff(failures, _random());
    }

    private void Set(AutoLoginState state, string? message)
    {
        if (State == state && Message == message)
            return;
        State = state;
        Message = message;
        Changed?.Invoke();
    }
}
