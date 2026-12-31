using WrapTuneMacOS.Signing;

namespace WrapTuneMacOS.Signing.Tests;

/// <summary>
/// End-to-end: sign in-process with the MacSign engine (throwaway self-signed cert
/// from <c>openssl</c>), then have the real <c>osslsigncode</c> binary — code that
/// shares nothing with the engine — confirm the signature. Self-skips (early
/// return — xUnit 2.x has no dynamic skip) when either tool is absent; CI installs
/// both via <c>brew install osslsigncode</c>.
/// </summary>
public sealed class PayloadSignerEndToEndTests
{
    [Fact]
    public async Task Signs_a_script_in_place_and_osslsigncode_confirms_the_signature()
    {
        var ossl = SigningTestEnv.LocateOsslsigncode();
        if (ossl is null) return;                          // osslsigncode not installed — skip.
        if (!await SigningTestEnv.HasOpenSslAsync()) return; // openssl not available — skip.

        var dir = Path.Combine(Path.GetTempPath(), "wt-sign-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var pfx = await SigningTestEnv.CreateSelfSignedPfxAsync(dir);

            var script = Path.Combine(dir, "install.ps1");
            await File.WriteAllTextAsync(script, "Write-Host 'hello from WrapTune'\n");

            var options = new SigningOptions
            {
                CertMode = CertMode.Pfx,
                PfxPath = pfx,
                Secret = SigningTestEnv.Password,
                TimestampUrl = null,   // no network dependency in the test
            };

            var signer = PayloadSigner.TryCreate(options, out var err);
            Assert.NotNull(signer);
            Assert.Null(err);

            var result = await signer!.SignAsync(dir, script, options);
            Assert.True(result.Success, result.Error);

            // The independent verifier must now find a signature on the file.
            var (_, vOut, vErr) = await ProcessRunner.RunAsync(ossl, ["verify", "-in", script], default, SigningTestEnv.ToolTimeout);
            Assert.DoesNotContain("No signature found", vOut + "\n" + vErr, StringComparison.OrdinalIgnoreCase);

            // Re-running must SKIP the now-signed file (don't clobber an existing
            // signature) — the engine detects it in-process, no external verify.
            var rerun = await signer.SignAsync(dir, script, options);
            Assert.True(rerun.Success, rerun.Error);

            // …and the two runs must not be reported alike.
            AssertSummary(result, SetupSignature.Signed, 1);
            AssertSummary(rerun, SetupSignature.AlreadySigned, 0);

            // A setup file that can't be signed, next to one that already is.
            var cmd = Path.Combine(dir, "install.cmd");
            await File.WriteAllTextAsync(cmd, "@echo off\r\n");
            var mixed = await signer.SignAsync(dir, cmd, options with { SignAllSignableFiles = true });
            AssertSummary(mixed, SetupSignature.NotSignable, 0);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task Signs_every_format_ps1_pe_and_msi_in_one_run()
    {
        var ossl = SigningTestEnv.LocateOsslsigncode();
        if (ossl is null) return;                          // osslsigncode not installed — skip.
        if (!await SigningTestEnv.HasOpenSslAsync()) return; // openssl not available — skip.

        var dir = Path.Combine(Path.GetTempPath(), "wt-sign-all-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var pfx = await SigningTestEnv.CreateSelfSignedPfxAsync(dir);

            // One payload of each signable format. The signing lib's own assembly
            // stands in as a real PE; the committed fixture is a real (tiny) MSI.
            var source = Path.Combine(dir, "source");
            Directory.CreateDirectory(source);
            var script = Path.Combine(source, "install.ps1");
            await File.WriteAllTextAsync(script, "Write-Host 'install'\n");
            var pe = Path.Combine(source, "helper.dll");
            File.Copy(typeof(PayloadSigner).Assembly.Location, pe);
            var msi = Path.Combine(source, "app.msi");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", "test.msi"), msi);

            var options = new SigningOptions
            {
                CertMode = CertMode.Pfx,
                PfxPath = pfx,
                Secret = SigningTestEnv.Password,
                SignAllSignableFiles = true,
            };

            var signer = PayloadSigner.TryCreate(options, out var err);
            Assert.NotNull(signer);

            var result = await signer!.SignAsync(source, script, options);
            Assert.True(result.Success, result.Error);

            // The independent verifier must find a signature on every format.
            foreach (var file in new[] { script, pe, msi })
            {
                var (_, vOut, vErr) = await ProcessRunner.RunAsync(ossl, ["verify", "-in", file], default, SigningTestEnv.ToolTimeout);
                Assert.DoesNotContain("No signature found", vOut + "\n" + vErr, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    private static void AssertSummary(SignResult result, SetupSignature setup, int signed, params string[] unconfirmed)
    {
        Assert.True(result.Success, result.Error);
        Assert.Equal(setup, result.Summary!.Setup);
        Assert.Equal(signed, result.Summary.SignedCount);
        Assert.Equal(unconfirmed, result.Summary.Unconfirmed);
        Assert.False(result.Summary.Timestamped);   // these tests never use a timestamp server
    }

    [Theory]
    [InlineData(MacSign.Signing.SignedFileOutcome.Signed, SetupSignature.Signed)]
    [InlineData(MacSign.Signing.SignedFileOutcome.AlreadySigned, SetupSignature.AlreadySigned)]
    public void Setup_file_is_recognized_however_its_accents_are_stored(
        MacSign.Signing.SignedFileOutcome outcome, SetupSignature expected)
    {
        var s = PayloadSigner.Summarize([new("/app/Cafe\u0301.exe", outcome)], "/app/Caf\u00e9.exe");
        Assert.Equal(expected, s.Setup);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_bad_setup_signature_stops_the_run_before_anything_is_signed(bool wholeFolder)
    {
        if (!await SigningTestEnv.HasOpenSslAsync()) return; // openssl not available — skip.
        var dir = Directory.CreateTempSubdirectory("wt-sign-bad-").FullName;
        try
        {
            var options = new SigningOptions
            {
                CertMode = CertMode.Pfx, PfxPath = await SigningTestEnv.CreateSelfSignedPfxAsync(dir), Secret = SigningTestEnv.Password,
                SignAllSignableFiles = wholeFolder,
            };
            var signer = PayloadSigner.TryCreate(options, out _)!;
            var script = Path.Combine(dir, "install.ps1");
            await File.WriteAllTextAsync(script, "Write-Host 'hi'\n");
            AssertSummary(await signer.SignAsync(dir, script, options), SetupSignature.Signed, 1);

            var signed = await File.ReadAllBytesAsync(script);
            await File.WriteAllBytesAsync(script, [.. "calc\n"u8, .. signed]);
            var other = Path.Combine(dir, "helper.ps1");
            const string helper = "Write-Host 'helper'\n";
            await File.WriteAllTextAsync(other, helper);

            async Task Refused(string expected)
            {
                var r = await signer.SignAsync(dir, script, options);
                Assert.False(r.Success);
                Assert.Contains(expected, r.Error);
                Assert.Equal(helper, await File.ReadAllTextAsync(other));
            }
            await Refused("changed after it was signed");

            await File.WriteAllBytesAsync(script, [.. "# Caf"u8, 0xE9, .. "\n"u8, .. signed]);   // Windows code page
            await Refused("turn signing off");

            // A block that reads as base64 but isn't a signature.
            await File.WriteAllTextAsync(script,
                "x\r\n# SIG # Begin signature block\r\n# AAAA\r\n# SIG # End signature block\r\n");
            await Refused("has a signature that can't be read");

            // A signature block cut short.
            await File.WriteAllBytesAsync(script, signed[..^200]);
            await Refused("signature block that can't be read");

            // Not signed at all, but in an encoding that can't be.
            await File.WriteAllBytesAsync(script, [.. "# Caf"u8, 0xE9, .. "\n"u8]);
            await Refused("isn't saved as UTF-8 or UTF-16");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task A_script_that_cant_be_signed_stops_a_whole_folder_run_before_it_starts()
    {
        if (!await SigningTestEnv.HasOpenSslAsync()) return; // openssl not available — skip.
        var dir = Directory.CreateTempSubdirectory("wt-sign-enc-").FullName;
        try
        {
            var options = new SigningOptions
            {
                CertMode = CertMode.Pfx, PfxPath = await SigningTestEnv.CreateSelfSignedPfxAsync(dir),
                Secret = SigningTestEnv.Password, SignAllSignableFiles = true,
            };
            var setup = Path.Combine(dir, "install.ps1");
            await File.WriteAllTextAsync(setup, "Write-Host 'hi'\n");
            await File.WriteAllBytesAsync(Path.Combine(dir, "zz.ps1"), [.. "# Caf"u8, 0xE9, .. "\n"u8]);

            var r = await PayloadSigner.TryCreate(options, out _)!.SignAsync(dir, setup, options);

            Assert.False(r.Success);
            Assert.Contains("zz.ps1", r.Error);
            Assert.Equal("Write-Host 'hi'\n", await File.ReadAllTextAsync(setup));

            // macOS's own metadata file for a script isn't a script.
            File.Move(Path.Combine(dir, "zz.ps1"), Path.Combine(dir, "._install.ps1"));
            AssertSummary(await PayloadSigner.TryCreate(options, out _)!.SignAsync(dir, setup, options),
                SetupSignature.Signed, 1);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
