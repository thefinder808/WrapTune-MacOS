using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using WrapTuneMacOS.Services;

namespace WrapTuneMacOS.UiTests;

/// <summary>
/// Offline tests for the updater's pure seams: version comparison, exact asset
/// selection, the daily auto-check throttle, and the swap script's safety
/// properties. The network/codesign/hdiutil paths are exercised manually against
/// real releases (and were proven in MacSign, where this updater originates).
/// </summary>
public sealed class UpdateServiceTests
{
    [Theory]
    [InlineData("v1.3.0", "1.2.0", true)]
    [InlineData("1.3.0", "1.2.0", true)]
    [InlineData("v1.2.0", "1.2.0", false)]
    [InlineData("v1.1.9", "1.2.0", false)]
    [InlineData("v2.0.0-rc.1", "1.2.0", true)]   // pre-release suffix tolerated
    [InlineData("v1.3.0", "dev", false)]          // unparseable current → never prompt
    [InlineData("garbage", "1.2.0", false)]       // unparseable latest → never prompt
    [InlineData("v1.3.0", null, false)]           // no version (dev build) → never prompt
    public void IsNewer_compares_release_tags_safely(string latest, string? current, bool expected)
        => Assert.Equal(expected, UpdateService.IsNewer(latest, current));

    [Fact]
    public void AssetNameFor_requires_an_exact_name_match_for_this_arch()
    {
        string[] assets =
        [
            "WrapTuneMacOS-1.3.0-osx-arm64.dmg",
            "WrapTuneMacOS-1.3.0-osx-x64.dmg",
            "WrapTuneMacOS-1.3.0-osx-arm64.dmg.sha256",   // near-miss must not match
            "SomethingElse-1.3.0-osx-arm64.dmg",
        ];

        var picked = UpdateService.AssetNameFor(assets, "1.3.0");
        Assert.NotNull(picked);
        Assert.Matches(@"^WrapTuneMacOS-1\.3\.0-osx-(arm64|x64)\.dmg$", picked);

        // A different version yields nothing rather than a wrong asset.
        Assert.Null(UpdateService.AssetNameFor(assets, "1.4.0"));
    }

    [Fact]
    public void ShouldAutoCheck_throttles_to_once_a_day()
    {
        var now = new DateTime(2026, 6, 9, 12, 0, 0, DateTimeKind.Utc);

        Assert.True(UpdateService.ShouldAutoCheck(null, now));                       // never checked
        Assert.True(UpdateService.ShouldAutoCheck("not-a-date", now));               // bad stamp → check
        Assert.True(UpdateService.ShouldAutoCheck(now.AddHours(-25).ToString("o"), now));
        Assert.False(UpdateService.ShouldAutoCheck(now.AddHours(-1).ToString("o"), now));
    }

    [Fact]
    public void SwapScript_waits_for_our_exit_and_rolls_back_on_failure()
    {
        var script = UpdateService.BuildSwapScript(12345);

        Assert.Contains("while kill -0 12345", script);          // waits for the old app to quit
        Assert.Contains("/usr/bin/ditto \"$2\" \"$1.new\"", script);
        Assert.Contains("/bin/mv \"$1.old\" \"$1\"", script);    // rollback path exists
        Assert.Contains("/usr/bin/open \"$1\"", script);         // relaunches the swapped bundle
        Assert.Contains("/bin/rm -f \"$0\"", script);            // self-deletes
        Assert.DoesNotContain("$installedAppPath", script);      // nothing interpolated but the pid
    }

    [Fact]
    public void InstalledAppPath_resolves_two_levels_up_from_the_executable_dir()
        => Assert.Equal("/Applications/WrapTune.app",
            UpdateService.InstalledAppPathFrom("/Applications/WrapTune.app/Contents/MacOS"));

    [AvaloniaFact]
    public void UpdateWindow_loads_and_shows_the_offered_version()
    {
        var info = new UpdateInfo("9.9.9", "Notes here", "https://example.test/rel", "x.dmg", "https://example.test/x.dmg");
        var w = new UpdateWindow(info, new UpdateService());
        w.Show();

        var title = w.FindControl<TextBlock>("TxtTitle");
        Assert.NotNull(title);
        Assert.Contains("9.9.9", title!.Text);
        Assert.NotNull(w.FindControl<Button>("BtnInstall"));
        Assert.NotNull(w.FindControl<Button>("BtnLater"));
    }

    [AvaloniaFact]
    public void UpdateWindow_names_every_footer_button_so_install_can_disable_them()
    {
        // All four must be reachable from code-behind: an in-flight install has
        // to disable Skip too, or skipping can force-quit the app when the
        // background install completes.
        var info = new UpdateInfo("9.9.9", "", "", "x.dmg", "https://example.test/x.dmg");
        var w = new UpdateWindow(info, new UpdateService());
        w.Show();

        Assert.NotNull(w.FindControl<Button>("BtnInstall"));
        Assert.NotNull(w.FindControl<Button>("BtnLater"));
        Assert.NotNull(w.FindControl<Button>("BtnSkip"));
        Assert.NotNull(w.FindControl<Button>("BtnReleasePage"));
    }

    [AvaloniaFact]
    public async Task UpdateWindow_waits_for_a_run_to_finish_before_installing()
    {
        var info = new UpdateInfo("9.9.9", "", "", "x.dmg", "https://example.test/x.dmg");
        var busy = true;
        var w = new UpdateWindow(info, new UpdateService(), () => busy);
        w.Show();

        var wait = w.WaitUntilIdleAsync(CancellationToken.None);
        await Task.Delay(400);
        Assert.False(wait.IsCompleted);
        Assert.Contains("Waiting for packaging", w.FindControl<TextBlock>("TxtUpdStatus")!.Text);

        busy = false;
        await wait.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [AvaloniaFact]
    public void UpdateWindow_asks_before_restarting_after_a_run()
    {
        var w = new UpdateWindow(new UpdateInfo("9.9.9", "", "", "x.dmg", "https://example.test/x.dmg"), new UpdateService());
        w.Show();

        w.OfferRestart();

        Assert.Equal("Restart to Update", w.FindControl<Button>("BtnInstall")!.Content);
        Assert.True(w.FindControl<Button>("BtnInstall")!.IsEnabled);
        Assert.False(w.IsInstalling);   // still free to package, or to close this window
    }

    [AvaloniaFact]
    public void Only_one_update_window_opens_at_a_time()
    {
        var main = new MainWindow();
        main.Show();
        var info = new UpdateInfo("9.9.9", "", "", "x.dmg", "https://example.test/x.dmg");

        main.ShowUpdateWindow(info);
        main.ShowUpdateWindow(info);
        var window = Assert.IsType<UpdateWindow>(Assert.Single(main.OwnedWindows));

        window.Close();
        main.ShowUpdateWindow(info);
        main.ShowUpdateWindow(info with { Version = "9.9.10" });   // replaces the older offer
        Assert.Equal("9.9.10", Assert.IsType<UpdateWindow>(Assert.Single(main.OwnedWindows)).Version);
    }

    [Theory]
    [InlineData("2.1.1", true)]
    [InlineData("2.1.1\" or anchor apple", false)]
    [InlineData("", false)]
    public void Install_requirement_only_accepts_plain_versions(string version, bool ok)
        => Assert.Equal(ok, UpdateService.InstallRequirement(version) is not null);

    [Fact]
    public async Task A_download_changed_after_verification_is_not_installed()
    {
        var dir = Directory.CreateTempSubdirectory("wraptune-test-").FullName;
        var dmg = Path.Combine(dir, "x.dmg");
        File.WriteAllText(dmg, "verified");
        var sha = await UpdateService.Sha256Async(dmg, default);
        File.WriteAllText(dmg, "swapped");

        var r = await new UpdateService().InstallAndRelaunchAsync(
            dmg, sha, "9.9.9", Path.Combine(dir, "WrapTune.app"), CancellationToken.None);

        Assert.False(r.Success);
        Assert.Contains("changed after it was verified", r.Detail);
        Directory.Delete(dir, true);
    }

    [AvaloniaFact]
    public async Task UpdateWindow_can_be_dismissed_while_it_waits_for_a_run()
    {
        var info = new UpdateInfo("9.9.9", "", "", "x.dmg", "https://example.test/x.dmg");
        var w = new UpdateWindow(info, new UpdateService(), () => true);
        using var cts = new CancellationTokenSource();

        var wait = w.WaitUntilIdleAsync(cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
    }

    /// <summary>Runs the real trust gate on a real signed DMG. macOS only, and only
    /// when pointed at one: the release workflow does that with each DMG it is about
    /// to publish, so a release the updater would refuse never ships.</summary>
    [Fact]
    public async Task VerifyAsync_accepts_a_genuine_release()
    {
        var dmg = Environment.GetEnvironmentVariable("WRAPTUNE_TEST_DMG");
        var version = Environment.GetEnvironmentVariable("WRAPTUNE_TEST_DMG_VERSION");
        if (string.IsNullOrEmpty(dmg) || string.IsNullOrEmpty(version)) return;

        var svc = new UpdateService();
        Assert.True(await svc.VerifyAsync(dmg, version, CancellationToken.None));
        Assert.False(await svc.VerifyAsync(dmg, version + ".1", CancellationToken.None));   // not the advertised version

        // Optionally install it too, over the bundle in this folder. The swap happens
        // once the test process exits, so the caller checks the outcome.
        if (Environment.GetEnvironmentVariable("WRAPTUNE_TEST_INSTALL_DIR") is not { Length: > 0 } dir) return;
        var copy = Path.Combine(dir, "download.dmg");   // the swap deletes its download
        File.Copy(dmg, copy);
        var r = await svc.InstallAndRelaunchAsync(copy, await UpdateService.Sha256Async(copy, default),
            version, Path.Combine(dir, "WrapTune.app"), CancellationToken.None);
        Assert.True(r.Success, r.Detail);
    }

    [Fact]
    public async Task DownloadAsync_propagates_cancellation_instead_of_reporting_failure()
    {
        // A cancelled download must not surface as "Download failed" — the
        // dialog distinguishes user cancellation from real errors.
        var svc = new UpdateService();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var info = new UpdateInfo("1.0.0", "", "", "x.dmg", "https://example.invalid/x.dmg");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => svc.DownloadAsync(info, progress: null, cts.Token));
    }
}
