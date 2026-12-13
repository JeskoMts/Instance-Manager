using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using InstanceManager.Models;
using InstanceManager.Services;
using InstanceManager.Storage;
using InstanceManager.ViewModels;
using Xunit;

namespace InstanceManager.Tests;

public sealed class LaunchServiceTests
{
    [Fact]
    public async Task PauseBetweenLaunches_StartsAfterTheJoinWait()
    {
        var joined = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task settled = LaunchService.WaitForJoinAndPauseAsync(() => joined.Task, 150, CancellationToken.None);
        await Task.Delay(200);
        Assert.False(settled.IsCompleted);

        var afterJoin = Stopwatch.StartNew();
        joined.SetResult();
        await settled.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(afterJoin.ElapsedMilliseconds >= 120);
    }

    [Fact]
    public async Task PauseBetweenLaunches_RespectsCancellationAfterJoining()
    {
        using var cts = new CancellationTokenSource();
        Task settled = LaunchService.WaitForJoinAndPauseAsync(() => Task.CompletedTask, 30_000, cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => settled.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task WaitForWindow_DetectsExitBeforeShowingAWindow()
    {
        using Process process = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit 0")
        {
            CreateNoWindow = true,
            UseShellExecute = false
        })!;
        process.WaitForExit();

        Assert.Equal(LaunchService.WindowResult.Exited,
            await LaunchService.WaitForWindowAsync(process, TimeSpan.FromSeconds(5), CancellationToken.None));
    }

    [Fact]
    public async Task WaitForWindow_DoesNotCountAWindowlessProcessAsReady()
    {
        using Process process = StartSleeper();
        try
        {
            var clock = Stopwatch.StartNew();
            Assert.Equal(LaunchService.WindowResult.TimedOut,
                await LaunchService.WaitForWindowAsync(process, TimeSpan.FromMilliseconds(400), CancellationToken.None));
            Assert.InRange(clock.ElapsedMilliseconds, 300, 5000);
        }
        finally
        {
            process.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public void FinishBatch_CorrectsAnEarlierAccountThatClosedWhileTheNextOpened()
    {
        using var tracker = new InstanceTracker();
        LaunchService service = CreateService(tracker);
        Account[] accounts = [new() { Username = "first" }, new() { Username = "second" }];
        var reports = new List<LaunchProgress>();
        Process second = StartSleeper();
        try
        {
            tracker.Track(accounts[1].Id, second);
            LaunchSummary summary = service.FinishBatch(accounts, [0, 1], 0, 0, new SyncProgress(reports.Add));

            Assert.Equal(new LaunchSummary(1, 1), summary);
            LaunchProgress failed = Assert.Single(reports);
            Assert.Equal(accounts[0].Id, failed.AccountId);
            Assert.Equal(LaunchStage.Failed, failed.Stage);
            Assert.True(tracker.IsRunning(accounts[1].Id));
        }
        finally
        {
            second.Kill(entireProcessTree: true);
        }
    }

    [Theory]
    [InlineData(JoinMode.Home, true, true)]
    [InlineData(JoinMode.PublicByLink, false, true)]
    [InlineData(JoinMode.PublicByLink, true, false)]
    [InlineData(JoinMode.PrivateServer, true, false)]
    [InlineData(JoinMode.PrivateByJobId, true, false)]
    public void ExtraWindowError_OnlyBlocksUnsupportedLaunches(JoinMode mode, bool enabled, bool blocked)
    {
        Assert.Equal(blocked, LaunchService.ExtraWindowError(mode, enabled) != null);
    }

    [Fact]
    public async Task LaunchAsync_SkipsAccountsThatAreAlreadyRunning_InsteadOfKillingThem()
    {
        using var tracker = new InstanceTracker();
        LaunchService service = CreateService(tracker);
        var account = new Account { UserId = 1, Username = "running" };
        Process running = StartSleeper();
        try
        {
            tracker.Track(account.Id, running);
            var reports = new List<LaunchProgress>();

            LaunchSummary summary = await service.LaunchAsync(
                new[] { account }, ServerTarget.Public(1), _ => null, new SyncProgress(reports.Add));

            Assert.Equal(new LaunchSummary(0, 0, 1), summary);
            Assert.Contains(reports, r => r.Stage == LaunchStage.Skipped);
            Assert.True(tracker.IsRunning(account.Id));
        }
        finally
        {
            running.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public async Task LaunchAsync_ReportsConfigurationErrorsOnce_WithoutRetrying()
    {
        using var tracker = new InstanceTracker();
        LaunchService service = CreateService(tracker);
        var account = new Account { UserId = 2, Username = "noversion" };
        var reports = new List<LaunchProgress>();

        LaunchSummary summary = await service.LaunchAsync(
            new[] { account }, ServerTarget.Public(1), _ => null, new SyncProgress(reports.Add));

        Assert.Equal(new LaunchSummary(0, 1), summary);
        Assert.Single(reports, r => r.Stage == LaunchStage.Starting);
        LaunchProgress failed = Assert.Single(reports, r => r.Stage == LaunchStage.Failed);
        Assert.Contains("No valid Roblox version", failed.Message, StringComparison.Ordinal);
        Assert.Equal(new[] { LaunchStage.Queued, LaunchStage.Starting, LaunchStage.Failed }, reports.Select(r => r.Stage));
    }

    [Theory]
    [InlineData(1, 0, false)]
    [InlineData(2, 0, true)]
    [InlineData(1, 1, true)]
    [InlineData(1, 5, true)]
    [InlineData(0, 3, false)]
    public void MultiInstanceIsNeeded_AsSoonAsALaunchLeavesMoreThanOneClientOpen(int starting, int alreadyRunning, bool expected)
    {
        Assert.Equal(expected, LaunchService.NeedsOwnWindows(starting, alreadyRunning));
    }

    [Fact]
    public void LaunchSummaryText_ListsOnlyWhatHappened()
    {
        Assert.Equal("Started 3.", ShellViewModel.Describe(new LaunchSummary(3, 0)));
        Assert.Equal("Started 2 · 1 failed · 4 already running.", ShellViewModel.Describe(new LaunchSummary(2, 1, 4)));
    }

    [Fact]
    public async Task LaunchAsync_BlockedClientStopsBatchBeforeEitherAccountStarts()
    {
        var host = new FakeRobloxProcessHost();
        host.Add(42, TimeSpan.FromMinutes(5), window: true, "RobloxPlayerBeta.exe");
        host.Protected.Add(42);
        using var manager = TestMultiInstance.Create(host);
        using var tracker = new InstanceTracker();
        LaunchService service = CreateService(tracker, manager);
        var reports = new List<LaunchProgress>();

        var error = await Assert.ThrowsAsync<LaunchBlockedException>(() =>
            service.LaunchAsync([new Account(), new Account()], ServerTarget.Public(1),
                _ => throw new InvalidOperationException("Should never start"), new SyncProgress(reports.Add)));

        Assert.Contains("42", error.Message);
        Assert.Empty(reports);
        Assert.Empty(host.Terminated);
    }

    private static LaunchService CreateService(InstanceTracker tracker, MultiInstanceManager? manager = null)
    {
        var settings = new FakeSettingsService();
        settings.Settings.MultiInstanceEnabled = manager != null;
        return new LaunchService(
            new DpapiSecureStore(),
            new RobloxAuthService(new HttpClient()),
            new RobloxLauncher(),
            tracker,
            manager ?? TestMultiInstance.Create(),
            settings);
    }

    private static Process StartSleeper() =>
        Process.Start(new ProcessStartInfo("powershell.exe", "-NoProfile -Command Start-Sleep -Seconds 30")
        {
            CreateNoWindow = true,
            UseShellExecute = false
        })!;

    private sealed class SyncProgress(Action<LaunchProgress> onReport) : IProgress<LaunchProgress>
    {
        public void Report(LaunchProgress value) => onReport(value);
    }

    private sealed class FakeSettingsService : ISettingsService
    {
        public AppSettings Settings { get; } = new();

        public void Save()
        {
        }
    }
}
