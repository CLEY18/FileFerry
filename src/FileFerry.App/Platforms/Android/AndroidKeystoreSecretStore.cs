using FileFerry.Core.Ports;

namespace FileFerry.App;

/// <summary>
/// Android adapter for <see cref="ISecretStore"/> over <see cref="SecureStorage"/>: on Android the
/// AES key lives in the Keystore and values in encrypted SharedPreferences (invariant:
/// the app token lives only here; the DB holds only a <c>token_ref</c>).
/// </summary>
public sealed class AndroidKeystoreSecretStore : ISecretStore
{
    /// <inheritdoc />
    public async Task<string?> GetAsync(string key, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ct.ThrowIfCancellationRequested();
        try
        {
            return await SecureStorage.Default.GetAsync(key);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // the platform storage speaks in exceptions where the port promises an answer: a key
            // it cannot serve - absent, corrupt, undecodable on this version - reads as "no
            // secret here", the sentence every caller already maps to an expired sign-in. A
            // throw here would ride every read path toward the command wrapper's last line.
            // The sign-out still owes a witness: the exception's own name only - never a key
            // identifier, never a payload (AGENTS: nothing secret ever enters the log).
            Android.Util.Log.WriteLine(Android.Util.LogPriority.Warn, "FileFerry",
                "keystore read failed, reads as no secret: " + ex.GetType().Name);
            return null;
        }
    }

    /// <inheritdoc />
    public async Task SetAsync(string key, string value, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(value);
        ct.ThrowIfCancellationRequested();
        await SecureStorage.Default.SetAsync(key, value);
    }

    /// <inheritdoc />
    public Task RemoveAsync(string key, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ct.ThrowIfCancellationRequested();
        SecureStorage.Default.Remove(key);
        return Task.CompletedTask;
    }
}
