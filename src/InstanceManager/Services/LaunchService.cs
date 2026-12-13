using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using InstanceManager.Models;
using InstanceManager.Storage;

namespace InstanceManager.Services;

public readonly record struct LaunchSummary(int Started, int Failed, int Skipped = 0)
{
    public int Total => Started + Failed;
}

public enum LaunchStage
{
    Queued,
    Starting,
    WaitingForWindow,
    Joining,
    Started,
    Failed,
    Skipped
}

public readonly record struct LaunchProgress(
    Guid AccountId, LaunchStage Stage, int Index, int Total, string Message, bool RequiresSignIn = false);

internal sealed class LaunchBlockedException(string message) : InvalidOperationException(message);

public sealed class LaunchService
{
    internal enum WindowResult { Opened, Exited, TimedOut, Unavailable }

    internal static bool NeedsOwnWindows(int starting, int alreadyRunning) =>
        starting > 0 && starting + alreadyRunning > 1;

    internal static string? ExtraWindowError(JoinMode mode, bool multiInstanceEnabled) =>
        !multiInstanceEnabled ? "Multi-instance is off. Only one account can run at a time." :
        mode == JoinMode.Home ? "Roblox Home uses one window. Select a game or server to launch multiple accounts." :
        null;

    internal static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ReadyPollInterval = TimeSpan.FromMilliseconds(250);
    internal static readonly TimeSpan JoinTimeout = TimeSpan.FromSeconds(20);
    private const int RetryPauseMs = 2000;

    private readonly DpapiSecureStore _secure;
    private readonly RobloxAuthService _auth;
    private readonly RobloxLauncher _launcher;
    private readonly InstanceTracker _tracker;
    private readonly MultiInstanceManager _multiInstance;
    private readonly ISettingsService _settings;
    private readonly AutoReconnectService? _autoReconnect;
    private readonly RobloxGraphicsService? _graphics;

    private readonly SemaphoreSlim _launchSlot = new(1, 1);

    public LaunchService(
        DpapiSecureStore secure,
        RobloxAuthService auth,
        RobloxLauncher launcher,
        InstanceTracker tracker,
        MultiInstanceManager multiInstance,
        ISettingsService settings,
        AutoReconnectService? autoReconnect = null,
        RobloxGraphicsService? graphics = null)
    {
        _secure = secure;
        _auth = auth;
        _launcher = launcher;
        _tracker = tracker;
        _multiInstance = multiInstance;
        _settings = settings;
        _autoReconnect = autoReconnect;
        _graphics = graphics;

        if (_autoReconnect != null)
            _autoReconnect.Relaunch = (account, target, version, ct) => LaunchOneAsync(account, target, version, ct);
    }

    public async Task<LaunchSummary> LaunchAsync(
        IReadOnlyList<Account> accounts,
        ServerTarget target,
        Func<Account, RobloxVersion?> resolveVersion,
        IProgress<LaunchProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(resolveVersion);

        ct.ThrowIfCancellationRequested();
        bool enabled = _settings.Settings.MultiInstanceEnabled;
        int starting = accounts.Count(account => !_tracker.IsRunning(account.Id));
        bool multiple = NeedsOwnWindows(starting, _tracker.RunningCount);
        if (multiple && ExtraWindowError(target.Mode, enabled) is string reason)
            throw new LaunchBlockedException(reason);

        _multiInstance.TryApply(enabled);
        if (multiple)
        {
            MultiInstancePreparation preparation = await Task.Run(_multiInstance.PrepareForLaunch, ct);
            if (!preparation.IsReady)
                throw new LaunchBlockedException(preparation.ErrorMessage);
        }

        int total = accounts.Count;
        var started = new List<int>();
        int failed = 0, skipped = 0;

        for (int i = 0; i < total; i++)
            progress?.Report(new LaunchProgress(accounts[i].Id, LaunchStage.Queued, i, total, "Queued"));

        for (int i = 0; i < total; i++)
        {
            ct.ThrowIfCancellationRequested();
            Account account = accounts[i];
            string position = $"({i + 1}/{total})";

            if (_tracker.IsRunning(account.Id))
            {
                skipped++;
                progress?.Report(new LaunchProgress(account.Id, LaunchStage.Skipped, i, total,
                    $"{account.DisplayLabel} is already running {position}"));
                continue;
            }

            string? error = null;
            bool ok = false;
            bool requiresSignIn = false;
            for (int attempt = 1; attempt <= 2 && !ok; attempt++)
            {
                progress?.Report(new LaunchProgress(account.Id, LaunchStage.Starting, i, total,
                    attempt == 1
                        ? $"Starting {account.DisplayLabel} {position}…"
                        : $"Retrying {account.DisplayLabel} {position}…"));
                try
                {
                    RobloxVersion? version = resolveVersion(account);
                    if (version == null || !version.IsValid)
                        throw new InvalidOperationException("No valid Roblox version for this account.");

                    void ReportStage(LaunchStage stage) =>
                        progress?.Report(new LaunchProgress(account.Id, stage, i, total,
                            stage == LaunchStage.Joining
                                ? $"{account.DisplayLabel} is joining the game {position}…"
                                : $"Waiting for {account.DisplayLabel} to open {position}…"));

                    var (_, ready) = await StartInSlotAsync(account, target, version, ct, ReportStage);
                    WindowResult result = await ready;
                    ok = result == WindowResult.Opened;
                    if (result == WindowResult.Exited)
                    {
                        error = "Roblox closed while starting.";
                        if (attempt == 1)
                            await Task.Delay(RetryPauseMs, ct);
                    }
                    else if (!ok)
                    {
                        // The process may still be alive. Retrying could replace a slow client.
                        error = result == WindowResult.TimedOut
                            ? $"No Roblox window appeared within {ReadyTimeout.TotalSeconds} seconds. Check whether Roblox is still starting."
                            : "Couldn't check the Roblox window.";
                        break;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    requiresSignIn = ex is RobloxAuthException { RequiresSignIn: true };
                    break;
                }
            }

            if (ok && !_tracker.IsRunning(account.Id))
            {
                ok = false;
                error = "Roblox closed while starting.";
            }

            if (ok)
            {
                started.Add(i);
                progress?.Report(new LaunchProgress(account.Id, LaunchStage.Started, i, total,
                    $"{account.DisplayLabel} is running {position}"));
            }
            else
            {
                failed++;
                progress?.Report(new LaunchProgress(account.Id, LaunchStage.Failed, i, total,
                    $"{account.DisplayLabel}: {error}", requiresSignIn));
            }
        }

        // An earlier client can disappear while a later account opens.
        return FinishBatch(accounts, started, failed, skipped, progress);
    }

    internal LaunchSummary FinishBatch(IReadOnlyList<Account> accounts, IReadOnlyList<int> started,
        int failed, int skipped, IProgress<LaunchProgress>? progress)
    {
        int running = 0;
        foreach (int i in started)
        {
            Account account = accounts[i];
            if (_tracker.IsRunning(account.Id))
            {
                running++;
                continue;
            }
            failed++;
            progress?.Report(new LaunchProgress(account.Id, LaunchStage.Failed, i, accounts.Count,
                $"{account.DisplayLabel}: Roblox closed before the other accounts finished launching."));
        }
        return new LaunchSummary(running, failed, skipped);
    }

    public async Task<Process?> LaunchOneAsync(
        Account account,
        ServerTarget target,
        RobloxVersion version,
        CancellationToken ct = default)
    {
        try
        {
            if (version is null || !version.IsValid)
                return null;

            _multiInstance.TryApply(_settings.Settings.MultiInstanceEnabled);
            (Process proc, _) = await StartInSlotAsync(account, target, version, ct).ConfigureAwait(false);
            return proc;
        }
        catch
        {
            return null;
        }
    }

    private async Task<(Process Process, Task<WindowResult> Ready)> StartInSlotAsync(
        Account account, ServerTarget target, RobloxVersion version, CancellationToken ct,
        Action<LaunchStage>? reportBatchStage = null)
    {
        await _launchSlot.WaitAsync(ct);
        Process proc;
        try
        {
            if (_tracker.IsRunning(account.Id))
                throw new InvalidOperationException("This account is already running.");
            if (_tracker.RunningCount > 0 && ExtraWindowError(target.Mode, _settings.Settings.MultiInstanceEnabled) is string reason)
                throw new InvalidOperationException(reason);

            proc = await LaunchCoreAsync(account, target, version, ct);
            // Reconnects register their own watcher as soon as LaunchOneAsync returns.
            if (reportBatchStage != null)
            {
                _autoReconnect?.RegisterLaunch(account, target, version, proc);
                reportBatchStage(LaunchStage.WaitingForWindow);
            }
        }
        catch
        {
            _launchSlot.Release();
            throw;
        }

        async Task WaitForJoin()
        {
            if (reportBatchStage == null || _autoReconnect == null || target.Mode == JoinMode.Home ||
                !_tracker.IsRunning(account.Id))
                return;
            reportBatchStage(LaunchStage.Joining);
            await _autoReconnect.WaitForJoinAsync(account.Id, JoinTimeout, ct);
        }

        return (proc, SettleThenReleaseAsync(proc, WaitForJoin, ct));
    }

    private async Task<WindowResult> SettleThenReleaseAsync(Process proc, Func<Task> waitForJoin, CancellationToken ct)
    {
        try
        {
            WindowResult result = await WaitForWindowAsync(proc, ReadyTimeout, ct);
            if (result == WindowResult.Opened)
                await WaitForJoinAndPauseAsync(waitForJoin, _settings.Settings.LaunchDelayMs, ct);
            return result;
        }
        finally
        {
            _launchSlot.Release();
        }
    }

    internal static async Task WaitForJoinAndPauseAsync(Func<Task> waitForJoin, int delay, CancellationToken ct)
    {
        await waitForJoin();
        if (delay > 0)
            await Task.Delay(delay, ct);
    }

    internal static async Task<WindowResult> WaitForWindowAsync(Process process, TimeSpan timeout, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                if (process.HasExited)
                    return WindowResult.Exited;
                process.Refresh();
                if (process.MainWindowHandle != IntPtr.Zero)
                    return WindowResult.Opened;
            }
            catch (InvalidOperationException)
            {
                return WindowResult.Exited;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return WindowResult.Unavailable;
            }

            if (clock.Elapsed >= timeout)
                return WindowResult.TimedOut;
            await Task.Delay(ReadyPollInterval, ct).ConfigureAwait(false);
        }
    }

    private async Task<Process> LaunchCoreAsync(Account account, ServerTarget target, RobloxVersion version, CancellationToken ct)
    {
        if (!_secure.TryUnprotect(account.EncryptedCookie, out string cookie))
            throw new RobloxAuthException(
                "This saved login can't be read here (it was saved under another Windows user). Add the account again to sign back in.",
                requiresSignIn: true);

        string ticket = await _auth.GetAuthTicketAsync(cookie, ct);
        long btid = account.BrowserTrackerId;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string url = RobloxLauncher.BuildLaunchUrl(ticket, target, btid, now);

        Process proc = await Task.Run(() =>
        {
            _graphics?.PrepareLaunch(version);
            // Right before the start: end Roblox tray processes (they would take the launch over) and, with
            // multi-instance on, free the single-instance lock so running clients aren't closed by this one.
            MultiInstancePreparation preparation = _multiInstance.PrepareForLaunch();
            if (!preparation.IsReady)
                throw new InvalidOperationException(preparation.ErrorMessage);
            return _launcher.Launch(version, url);
        }, ct);
        _tracker.Track(account.Id, proc);
        return proc;
    }
}
