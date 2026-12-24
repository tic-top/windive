sealed record CodexCLIExecutableLocator(string Application, string Executable)
{
    public static CodexCLIExecutableLocator Locate() => throw new InvalidOperationException(UICore.Text("notice.loginHelperMissing"));
}
