using System.Globalization;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using Microsoft.Extensions.Logging;
using Omny.Core.Tenancy;

namespace Omny.Core.Caching.DynamoDb;

/// <summary>
/// One item per key in a table whose partition key is the string "pk" and whose time to live attribute is "expires".
/// A failed read or fill only costs the caller a database query. A failed invalidation throws.
/// </summary>
public sealed class DynamoDbTenantCacheStore(IAmazonDynamoDB client, string table, ILogger logger) : ITenantCacheStore
{
    public const string KeyAttribute = "pk";
    public const string ExpiryAttribute = "expires";

    public async ValueTask<TenantCacheRead?> ReadAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            var response = await client.GetItemAsync(new GetItemRequest
            {
                TableName = table, Key = new() { [KeyAttribute] = new(key) }, ConsistentRead = true
            }, cancellationToken);
            if (response.Item is not { Count: > 0 } item) return new TenantCacheRead(null, null);
            // DynamoDB removes expired items late, so the time is checked here too.
            var live = item.TryGetValue(ExpiryAttribute, out var expires)
                && long.Parse(expires.N, CultureInfo.InvariantCulture) > DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return new TenantCacheRead(live && item.TryGetValue("value", out var value) ? value.S : null, item["version"].S);
        }
        catch (Exception error) when (IsUnavailable(error, cancellationToken))
        {
            logger.LogWarning("Cache read failed: {ErrorType}", error.GetType().Name);
            return null;
        }
    }

    public async ValueTask FillAsync(string key, string value, string? version, TimeSpan lifetime,
        CancellationToken cancellationToken)
    {
        var item = Item(key, lifetime);
        item["value"] = new(value);
        var request = new PutItemRequest
        {
            TableName = table, Item = item,
            ConditionExpression = version is null ? "attribute_not_exists(#key)" : "#version = :seen",
            ExpressionAttributeNames = version is null
                ? new() { ["#key"] = KeyAttribute } : new() { ["#version"] = "version" }
        };
        if (version is not null) request.ExpressionAttributeValues = new() { [":seen"] = new(version) };
        try { await client.PutItemAsync(request, cancellationToken); }
        catch (ConditionalCheckFailedException) { }
        catch (Exception error) when (IsUnavailable(error, cancellationToken))
        {
            logger.LogWarning("Cache fill failed: {ErrorType}", error.GetType().Name);
        }
    }

    // The item stays without a value, so that a fill which read the previous version is refused.
    public async ValueTask InvalidateAsync(string key, CancellationToken cancellationToken) =>
        await client.PutItemAsync(new PutItemRequest { TableName = table, Item = Item(key, TimeSpan.FromDays(1)) },
            cancellationToken);

    /// <summary>Creates the table for a local emulator. Deployments provision it with the rest of the application.</summary>
    public static async Task CreateTableAsync(IAmazonDynamoDB client, string table, CancellationToken cancellationToken)
    {
        try
        {
            await client.CreateTableAsync(new CreateTableRequest
            {
                TableName = table, BillingMode = BillingMode.PAY_PER_REQUEST,
                KeySchema = [new(KeyAttribute, KeyType.HASH)],
                AttributeDefinitions = [new(KeyAttribute, ScalarAttributeType.S)]
            }, cancellationToken);
        }
        catch (ResourceInUseException) { }
    }

    private static Dictionary<string, AttributeValue> Item(string key, TimeSpan lifetime) => new()
    {
        [KeyAttribute] = new(key),
        ["version"] = new(Guid.NewGuid().ToString("N")),
        [ExpiryAttribute] = new() { N = DateTimeOffset.UtcNow.Add(lifetime).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) }
    };

    private static bool IsUnavailable(Exception error, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested
        && error is AmazonServiceException or AmazonClientException or HttpRequestException or OperationCanceledException or TimeoutException;
}
