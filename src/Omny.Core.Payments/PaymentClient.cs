using System.Net.Http.Json;

namespace Omny.Core.Payments;

/// <summary>Calls the payment routes of the same site, with the browser's session.</summary>
public sealed class PaymentClient(HttpClient http, string basePath = "/api/payments")
{
    public Task<PaymentAccountView> AccountAsync(CancellationToken cancellationToken = default) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Get, basePath + "/account"),
            PaymentJson.Default.PaymentAccountView, cancellationToken);

    public Task<PaymentAccountView> SaveAccountAsync(SavePaymentAccountRequest account,
        CancellationToken cancellationToken = default) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Put, basePath + "/account")
        {
            Content = JsonContent.Create(account, PaymentJson.Default.SavePaymentAccountRequest)
        }, PaymentJson.Default.PaymentAccountView, cancellationToken);

    public async Task RemoveAccountAsync(CancellationToken cancellationToken = default)
    {
        using var request = WithCsrf(new HttpRequestMessage(HttpMethod.Delete, basePath + "/account"));
        using var response = await http.SendAsync(request, cancellationToken);
        await EnsureAsync(response, cancellationToken);
    }

    /// <summary>The caller's own payments.</summary>
    public Task<IReadOnlyList<PaymentView>> MineAsync(CancellationToken cancellationToken = default) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Get, basePath + "/mine"),
            PaymentJson.Default.IReadOnlyListPaymentView, cancellationToken);

    /// <summary>Every payment made to the tenant. The caller must be allowed to see them.</summary>
    public Task<IReadOnlyList<PaymentView>> AllAsync(CancellationToken cancellationToken = default) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Get, basePath),
            PaymentJson.Default.IReadOnlyListPaymentView, cancellationToken);

    /// <summary>Takes the money for an approved checkout. It is safe to call again.</summary>
    public Task<PaymentView> CompleteAsync(Guid paymentId, CancellationToken cancellationToken = default) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Post, $"{basePath}/{paymentId:D}/complete"),
            PaymentJson.Default.PaymentView, cancellationToken);

    public Task<PaymentView> CancelAsync(Guid paymentId, CancellationToken cancellationToken = default) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Post, $"{basePath}/{paymentId:D}/cancel"),
            PaymentJson.Default.PaymentView, cancellationToken);

    private async Task<T> SendAsync<T>(HttpRequestMessage request,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type, CancellationToken cancellationToken)
    {
        using (request)
        {
            using var response = await http.SendAsync(WithCsrf(request), cancellationToken);
            await EnsureAsync(response, cancellationToken);
            return await response.Content.ReadFromJsonAsync(type, cancellationToken)
                ?? throw new PaymentRequestException(502, "The server returned no data.");
        }
    }

    // Core's browser sessions reject a change without this header, which another site cannot add.
    private static HttpRequestMessage WithCsrf(HttpRequestMessage request)
    {
        request.Headers.Add("X-Omny-CSRF", "1");
        return request;
    }

    private static async Task EnsureAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return;
        string? message = null;
        try
        {
            message = (await response.Content.ReadFromJsonAsync(PaymentJson.Default.PaymentError, cancellationToken))?.Error;
        }
        catch (Exception exception) when (exception is System.Text.Json.JsonException or NotSupportedException)
        {
            // Not every failure comes from the payment routes, so it may have no JSON body.
        }
        throw new PaymentRequestException((int)response.StatusCode, message ?? $"The request failed ({(int)response.StatusCode}).");
    }
}

public sealed class PaymentRequestException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}
