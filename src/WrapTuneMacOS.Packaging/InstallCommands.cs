namespace WrapTuneMacOS.Packaging;

/// <summary>
/// The install and uninstall commands to paste into Intune's Program page for a
/// package. Only commands WrapTune can stand behind are offered: silent switches come
/// from the installer's own format, never from its file name, and an uninstall command
/// is left out when there is nothing in the package to base one on.
/// </summary>
/// <param name="Install">The install command. Always runnable, but see <paramref name="Note"/>.</param>
/// <param name="Uninstall">The uninstall command, or null when WrapTune can't tell.</param>
/// <param name="Note">What the user still has to do or know, or null.</param>
public sealed record InstallCommands(string Install, string? Uninstall, string? Note = null)
{
    // Intune starts commands from a 32-bit process, where plain powershell.exe or cmd.exe
    // is the 32-bit one and sees a redirected registry and System32. Sysnative reaches
    // the 64-bit one. Intune doesn't expand variables in uninstall commands, so the path
    // is spelled out there.
    private const string InstallSystem = @"%SystemRoot%\Sysnative\";
    private const string UninstallSystem = @"C:\Windows\Sysnative\";
    private const string PowerShell = @"WindowsPowerShell\v1.0\powershell.exe -NoProfile -ExecutionPolicy Bypass -File ";
    private const string InstallPowerShell = InstallSystem + PowerShell;
    private const string UninstallPowerShell = UninstallSystem + PowerShell;

    /// <summary>PSAppDeployToolkit's entry points (v4 and v3), which take the deployment type.</summary>
    private static readonly string[] ToolkitNames = ["Invoke-AppDeployToolkit", "Deploy-Application"];

    /// <param name="sourceFolder">The packaged folder; Intune runs commands from its root.</param>
    /// <param name="setupFile">Full path of the setup file inside it.</param>
    /// <param name="msi">The setup file's MSI metadata, when it is an MSI that could be read.</param>
    public static InstallCommands For(string sourceFolder, string setupFile, MsiInfo? msi)
    {
        var setup = Quote(sourceFolder, setupFile);
        var extension = Path.GetExtension(setupFile).ToLowerInvariant();
        bool toolkit = ToolkitNames.Contains(
            Path.GetFileNameWithoutExtension(setupFile), StringComparer.OrdinalIgnoreCase);

        switch (extension)
        {
            case ".msi":
                return msi?.MsiProductCode is { Length: > 0 } code
                    ? new($"msiexec /i {setup} /qn /norestart", $"msiexec /x \"{code}\" /qn /norestart")
                    : new($"msiexec /i {setup} /qn /norestart", null,
                        "The MSI's product code couldn't be read, so add the uninstall command yourself.");

            case ".ps1" when toolkit:
                return new($"{InstallPowerShell}{setup} -DeploymentType Install",
                    $"{UninstallPowerShell}{setup} -DeploymentType Uninstall");

            case ".exe" when toolkit:
                return new($"{setup} -DeploymentType Install", $"{setup} -DeploymentType Uninstall");

            case ".ps1":
                return Script(s => InstallPowerShell + s, s => UninstallPowerShell + s);

            case ".cmd" or ".bat":
                return Script(s => InstallSystem + CommandShell(s), s => UninstallSystem + CommandShell(s));
        }

        const string addUninstall = "Add the uninstall command from the installer's documentation.";
        return InstallerFormatReader.Read(setupFile) switch
        {
            InstallerFormat.Burn => new($"{setup} /quiet /norestart", $"{setup} /uninstall /quiet /norestart"),
            InstallerFormat.Inno => new($"{setup} /VERYSILENT /SUPPRESSMSGBOXES /NORESTART", null,
                "Made with Inno Setup. " + addUninstall),
            InstallerFormat.Nsis => new($"{setup} /S", null, "Made with NSIS. " + addUninstall),
            _ => new(setup, null,
                "Add this installer's silent switch, or Intune's install will hang. " + addUninstall),
        };

        InstallCommands Script(Func<string, string> install, Func<string, string> uninstall)
        {
            var partner = UninstallScript(setupFile);
            return partner is not null
                ? new(install(setup), uninstall(Quote(sourceFolder, partner)))
                : new(install(setup), null, UninstallNames(setupFile) is [var missing, ..]
                    ? $"Put {missing} next to the setup file to get an uninstall command."
                    : "Add the uninstall command yourself.");
        }
    }

    /// <summary>cmd /c drops the first and last quote when the text between them holds
    /// certain characters, so the whole command gets a pair of its own to lose.</summary>
    private static string CommandShell(string quotedScript) => $"cmd.exe /c \"{quotedScript}\"";

    private static string Quote(string sourceFolder, string file) =>
        "\"" + Path.GetRelativePath(sourceFolder, file).Replace(Path.DirectorySeparatorChar, '\\') + "\"";

    /// <summary>The script that undoes <paramref name="setupFile"/>, if the package has one.</summary>
    private static string? UninstallScript(string setupFile)
    {
        var siblings = Directory.EnumerateFiles(Path.GetDirectoryName(setupFile)!).ToList();
        return UninstallNames(setupFile)
            .Select(name => siblings.Find(f => name.Equals(Path.GetFileName(f), StringComparison.OrdinalIgnoreCase)))
            .FirstOrDefault(f => f is not null);
    }

    /// <summary>Install-Foo.ps1 pairs with Uninstall-Foo.ps1; anything else with uninstall.ps1.</summary>
    private static List<string> UninstallNames(string setupFile)
    {
        var name = Path.GetFileName(setupFile);
        var names = new List<string>();
        int at = name.IndexOf("install", StringComparison.OrdinalIgnoreCase);
        // An uninstall script picked as the setup file has no partner of its own.
        if (at >= 0 && !name.Contains("uninstall", StringComparison.OrdinalIgnoreCase))
            names.Add(name[..at] + (char.IsUpper(name[at]) ? "Uninstall" : "uninstall") + name[(at + "install".Length)..]);
        var plain = "uninstall" + Path.GetExtension(name).ToLowerInvariant();
        if (!name.Equals(plain, StringComparison.OrdinalIgnoreCase) &&
            !names.Contains(plain, StringComparer.OrdinalIgnoreCase))
            names.Add(plain);
        return names;
    }
}
