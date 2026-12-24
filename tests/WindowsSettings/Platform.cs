sealed record CodexCLIExecutableLocator(string Application, string Executable)
{
    public static CodexCLIExecutableLocator Locate() => throw new InvalidOperationException(UICore.Text("notice.loginHelperMissing"));
}

sealed class LoginFailure(string category, string message, Exception? inner = null) : InvalidOperationException(message, inner)
{
    public const string Authorization = "authorization", Credentials = "credentials";
    public string Category => category;
}
