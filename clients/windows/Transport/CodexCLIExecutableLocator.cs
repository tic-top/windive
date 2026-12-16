using Windows.ApplicationModel;
using Windows.Management.Deployment;

sealed record CodexCLIExecutableLocator(string Application, string Executable)
{
    public static CodexCLIExecutableLocator Locate()
    {
        var manager = new PackageManager();
        return Locate(family => manager.FindPackagesForUser("", family), Environment.GetEnvironmentVariable("CODEX_CLI_PATH"));
    }

    internal static CodexCLIExecutableLocator Locate(Func<string, IEnumerable<Package>> installed, string? specified)
    {
        foreach (var family in new[] { "OpenAI.Codex_2p2nqsd0c76g0", "OpenAI.ChatGPT-Desktop_2p2nqsd0c76g0" })
        {
            foreach (var package in installed(family))
            {
                if (package.Id.FamilyName != family || package.IsResourcePackage || package.IsBundle ||
                    package.SignatureKind != PackageSignatureKind.Store || !package.Status.VerifyIsOK()) continue;
                var resources = Path.Combine(package.InstalledPath, "app", "resources");
                foreach (var relative in new[] { "codex.exe", @"codex-cli\bin\codex.exe" })
                {
                    var executable = Path.Combine(resources, relative);
                    if (specified != null && !StringComparer.OrdinalIgnoreCase.Equals(specified, executable)) continue;
                    if (File.Exists(executable)) return new($@"shell:AppsFolder\{family}!App", executable);
                }
            }
        }
        throw new InvalidOperationException(UICore.Text("notice.loginHelperMissing"));
    }
}
