using System.Security.Cryptography;
using System.Text;

namespace Omny.Core.Tenancy;

public sealed record SessionScope(string TenantId, string Domain);

public interface IBrowserSessionStore
{
    ValueTask CreateAsync(SessionScope scope, string hash, TenantSubject subject, CancellationToken cancellationToken);
    ValueTask<TenantSubject?> FindAsync(SessionScope scope, string hash, CancellationToken cancellationToken);
    ValueTask<bool> RotateAsync(SessionScope scope, string hash, string nextHash, CancellationToken cancellationToken);
    ValueTask RemoveAsync(SessionScope scope, string hash, CancellationToken cancellationToken);
    ValueTask<long> RevokeAsync(SessionScope scope, TenantSubject subject, CancellationToken cancellationToken);
}

public sealed class BrowserSessions(IBrowserSessionStore store)
{
    public const string CookieName = "__Host-omny_session";
    public const string CsrfHeader = "X-Omny-CSRF";
    public static readonly TimeSpan IdleLifetime = TimeSpan.FromMinutes(30);

    public async ValueTask<string> CreateAsync(SessionScope scope, TenantSubject subject, CancellationToken token)
    {
        var value = NewToken();
        await store.CreateAsync(scope, Hash(value), subject, token);
        return value;
    }

    public ValueTask<TenantSubject?> FindAsync(SessionScope scope, string value, CancellationToken token) =>
        store.FindAsync(scope, Hash(value), token);

    public async ValueTask<string?> RotateAsync(SessionScope scope, string value, CancellationToken token)
    {
        var next = NewToken();
        return await store.RotateAsync(scope, Hash(value), Hash(next), token) ? next : null;
    }

    public ValueTask RemoveAsync(SessionScope scope, string value, CancellationToken token) =>
        store.RemoveAsync(scope, Hash(value), token);

    public ValueTask<long> RevokeAsync(SessionScope scope, TenantSubject subject, CancellationToken token) =>
        store.RevokeAsync(scope, subject, token);

    public static string? ReadCookie(string? cookies)
    {
        string? result = null;
        foreach (var pair in (cookies ?? "").Split(';'))
        {
            var part = pair.Trim();
            if (!part.StartsWith(CookieName + "=", StringComparison.Ordinal))
                continue;
            var value = part[(CookieName.Length + 1)..];
            if (result is not null || value.Length != 43 ||
                value.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_')))
                return null;
            result = value;
        }
        return result;
    }

    private static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(value)));
}
