using System.Buffers.Binary;
using System.Text;

namespace WrapTuneMacOS.Packaging.Tests;

public sealed class InstallCommandsTests : IDisposable
{
    private const string Ps = @"\Sysnative\WindowsPowerShell\v1.0\powershell.exe -NoProfile -ExecutionPolicy Bypass -File ";
    private readonly TestWorkspace _ws = new();
    public void Dispose() => _ws.Dispose();

    private InstallCommands For(string setup, byte[]? content = null, MsiInfo? msi = null) =>
        InstallCommands.For(_ws.Source, _ws.AddSourceFile(setup, content ?? [0]), msi);

    [Fact]
    public void Msi_uses_its_product_code_to_uninstall()
    {
        var c = For("sub/app setup.msi", msi: new MsiInfo { MsiProductCode = "{1234}" });
        Assert.Equal(new InstallCommands(@"msiexec /i ""sub\app setup.msi"" /qn /norestart",
            @"msiexec /x ""{1234}"" /qn /norestart"), c);
    }

    [Fact]
    public void Unreadable_msi_gets_no_uninstall_command()
    {
        var c = For("app.msi");
        Assert.Null(c.Uninstall);
        Assert.NotNull(c.Note);
    }

    [Theory]
    [InlineData("install.ps1", "Uninstall.ps1")]
    [InlineData("Install-Zoom.ps1", "uninstall-zoom.ps1")]
    [InlineData("setup.ps1", "uninstall.ps1")]
    [InlineData("Install-Zoom.ps1", "uninstall.ps1")]
    public void Script_pairs_with_the_uninstall_script_beside_it(string setup, string uninstall)
    {
        _ws.AddSourceFile("a/" + uninstall, "x");
        var c = For("a/" + setup);
        Assert.Equal($@"%SystemRoot%{Ps}""a\{setup}""", c.Install);
        // Intune doesn't expand variables in the uninstall command.
        Assert.Equal($@"C:\Windows{Ps}""a\{uninstall}""", c.Uninstall);
        Assert.Null(c.Note);
    }

    [Theory]
    [InlineData("install.ps1", "uninstall.ps1")]
    [InlineData("Install-Zoom.ps1", "Uninstall-Zoom.ps1")]
    [InlineData("setup.cmd", "uninstall.cmd")]
    public void Script_without_a_partner_says_which_file_to_add(string setup, string missing)
    {
        var c = For(setup);
        Assert.Null(c.Uninstall);
        Assert.Contains(missing, c.Note);
    }

    [Fact]
    public void Uninstall_script_as_the_setup_file_is_not_its_own_partner()
    {
        var c = For("uninstall.ps1");
        Assert.Null(c.Uninstall);
    }

    [Fact]
    public void Batch_file_runs_through_cmd()
    {
        _ws.AddSourceFile("uninstall.bat", "x");
        var c = For("install (x64).bat");
        Assert.Equal(@"%SystemRoot%\Sysnative\cmd.exe /c """"install (x64).bat""""", c.Install);
        Assert.Equal(@"C:\Windows\Sysnative\cmd.exe /c """"uninstall.bat""""", c.Uninstall);
    }

    [Theory]
    [InlineData("Invoke-AppDeployToolkit.exe")]
    [InlineData("Deploy-Application.exe")]
    public void Toolkit_uses_its_deployment_types(string setup)
    {
        var c = For(setup);
        Assert.Equal(new InstallCommands($@"""{setup}"" -DeploymentType Install", $@"""{setup}"" -DeploymentType Uninstall"), c);
    }

    [Fact]
    public void Toolkit_script_uses_its_deployment_types()
    {
        var c = For("Invoke-AppDeployToolkit.ps1");
        Assert.EndsWith(@"-File ""Invoke-AppDeployToolkit.ps1"" -DeploymentType Install", c.Install);
        Assert.EndsWith(@"-File ""Invoke-AppDeployToolkit.ps1"" -DeploymentType Uninstall", c.Uninstall);
    }

    [Theory]
    [InlineData("JR.Inno.Setup", InstallerFormat.Inno, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART")]
    [InlineData("Nullsoft.NSIS.exehead", InstallerFormat.Nsis, "/S")]
    public void Exe_switches_come_from_the_installers_manifest(string identity, InstallerFormat format, string switches)
    {
        var exe = Exe($"<assembly><assemblyIdentity name=\"{identity}\"/></assembly>");
        var c = For("setup.exe", exe);
        Assert.Equal(format, InstallerFormatReader.Read(Path.Combine(_ws.Source, "setup.exe")));
        Assert.Equal($"\"setup.exe\" {switches}", c.Install);
        Assert.Null(c.Uninstall);
        Assert.Contains("uninstall", c.Note);
    }

    [Fact]
    public void Burn_bundle_uninstalls_itself()
    {
        var c = For("setup.exe", Exe("<assembly/>", section: ".wixburn"));
        Assert.Equal(new InstallCommands("\"setup.exe\" /quiet /norestart", "\"setup.exe\" /uninstall /quiet /norestart"), c);
    }

    [Fact]
    public void Installer_carried_inside_another_exe_is_not_mistaken_for_it()
    {
        byte[] outer = [.. Exe("<assembly/>"), .. Exe("<assemblyIdentity name=\"JR.Inno.Setup\"/>")];
        var c = For("setup.exe", outer);
        Assert.Equal("\"setup.exe\"", c.Install);
        Assert.Contains("silent switch", c.Note);
    }

    [Fact]
    public void Damaged_exe_is_unknown_not_an_error()
    {
        var good = Exe("<assemblyIdentity name=\"JR.Inno.Setup\"/>");
        for (int length = 0; length < 0x260; length += 7)
            Assert.Equal("\"setup.exe\"", For("setup.exe", good[..length]).Install);
        var random = new Random(1);
        for (int i = 0; i < 3000; i++)
        {
            var bad = (byte[])good.Clone();
            for (int n = 0; n < 4; n++) bad[0x80 + random.Next(bad.Length - 0x80)] = (byte)random.Next(256);
            For("setup.exe", bad);   // must not throw
        }
    }

    [Fact]
    public async Task Packaging_returns_and_logs_the_commands()
    {
        var setup = _ws.AddSourceFile("install.cmd", "x");
        var lines = new List<string>();
        var r = await new IntuneWinWriter().PackageAsync(
            new PackageRequest(_ws.Source, setup, _ws.Output, Overwrite: true), new Lines(lines));
        Assert.True(r.Success, r.Error);
        Assert.Contains("Install command: " + r.Commands!.Install, lines);
        Assert.Contains("Note: " + r.Commands.Note, lines);
    }

    private sealed class Lines(List<string> to) : IProgress<string>
    {
        public void Report(string value) => to.Add(value);
    }

    /// <summary>A minimal PE32 file with one resource section holding <paramref name="manifest"/>.</summary>
    private static byte[] Exe(string manifest, string section = ".other")
    {
        const int pe = 0x80, optional = pe + 24, sections = optional + 0xE0, raw = 0x200, rva = 0x1000;
        var text = Encoding.UTF8.GetBytes(manifest);
        var b = new byte[raw + 0x200 + text.Length];
        void U16(int at, int v) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(at), (ushort)v);
        void U32(int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at), v);
        b[0] = (byte)'M'; b[1] = (byte)'Z';
        U32(0x3C, pe);
        U32(pe, 0x4550);
        U16(pe + 4, 0x14C); U16(pe + 6, 2); U16(pe + 20, 0xE0); U16(pe + 22, 0x102);
        U16(optional, 0x10B);
        U32(optional + 32, 0x1000); U32(optional + 36, 0x200);
        U32(optional + 56, 0x3000); U32(optional + 60, raw);
        U16(optional + 68, 2); U32(optional + 92, 16);
        U32(optional + 96 + 16, rva); U32(optional + 100 + 16, (uint)(b.Length - raw));   // resource table
        Encoding.ASCII.GetBytes(".rsrc").CopyTo(b, sections);
        U32(sections + 8, (uint)(b.Length - raw)); U32(sections + 12, rva);
        U32(sections + 16, (uint)(b.Length - raw)); U32(sections + 20, raw);
        Encoding.ASCII.GetBytes(section).CopyTo(b, sections + 40);
        U32(sections + 48, 0x10); U32(sections + 52, 0x2000);

        // type 24 → name 1 → language 1033 → data
        void Dir(int at, uint id, uint target) { U16(raw + at + 14, 1); U32(raw + at + 16, id); U32(raw + at + 20, target); }
        Dir(0, 24, 0x80000000 | 0x20);
        Dir(0x20, 1, 0x80000000 | 0x40);
        Dir(0x40, 1033, 0x60);
        U32(raw + 0x60, rva + 0x100); U32(raw + 0x64, (uint)text.Length);
        text.CopyTo(b, raw + 0x100);
        return b;
    }
}
