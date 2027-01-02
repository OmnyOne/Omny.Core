internal static class Check
{
    public static void That(bool condition, string failure)
    {
        if (!condition) throw new InvalidOperationException("FAIL " + failure);
    }

    public static async Task<TException> ThrowsAsync<TException>(Func<Task> work, string failure) where TException : Exception
    {
        try { await work(); }
        catch (TException exception) { return exception; }
        throw new InvalidOperationException("FAIL " + failure);
    }

    public static void Pass(string name) => Console.WriteLine("PASS " + name);
}

/// <summary>Answers every request with a refusal and notes whether it carried Core's CSRF header.</summary>
internal sealed class Recorder : HttpMessageHandler
{
    public List<bool> Protected { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Protected.Add(request.Headers.Contains("X-Omny-CSRF"));
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden));
    }
}
