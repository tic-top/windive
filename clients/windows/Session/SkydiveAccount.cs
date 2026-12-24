using System;
using System.Threading;
using System.Threading.Tasks;

sealed class SkydiveAccount(Func<CancellationToken, Task> read, Func<CancellationToken, Task> signIn)
{
    CancellationTokenSource work = new();

    public SettingsCore.Account View { get; private set; } = SettingsCore.AccountState(null);
    public bool SigningIn { get; private set; }
    public string? Problem { get; private set; }
    public event Action? Changed;

    public Task Check() => SigningIn ? Task.CompletedTask : ReadState(Begin());

    public async Task Perform(string action)
    {
        Problem = null;
        if (action != "signIn")
        {
            await Check();
            return;
        }
        var token = Begin();
        SigningIn = true;
        Changed?.Invoke();
        try { await signIn(token); }
        catch (Exception error) when (!token.IsCancellationRequested) { Problem = error.Message; }
        catch (Exception) { }
        if (token.IsCancellationRequested) return;
        SigningIn = false;
        await ReadState(token);
    }

    public Task Cancel()
    {
        if (!SigningIn) return Task.CompletedTask;
        SigningIn = false;
        return Check();
    }

    CancellationToken Begin()
    {
        work.Cancel();
        work = new();
        return work.Token;
    }

    async Task ReadState(CancellationToken token)
    {
        View = SettingsCore.AccountState(null);
        Changed?.Invoke();
        string outcome = "use";
        try { await read(token); }
        catch (Exception error)
        {
            outcome = (error as SettingsCore.Failure ?? error.InnerException as SettingsCore.Failure)?.Code ?? "failed";
        }
        if (token.IsCancellationRequested) return;
        View = SettingsCore.AccountState(outcome);
        Changed?.Invoke();
    }
}
