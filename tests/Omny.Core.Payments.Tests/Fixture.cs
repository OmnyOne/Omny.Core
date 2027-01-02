using System.Security.Cryptography;
using Omny.Core.Payments;
using Omny.Core.Payments.Server;
using Omny.Core.Payments.Testing;
using Omny.Core.Sql;
using Omny.Core.Sql.Dapper;
using Omny.Core.Tenancy;

/// <summary>Records what a payment bought, as an application would.</summary>
internal sealed class TicketHandler : IPaymentHandler
{
    public string Purpose => "ticket";
    public string? Refusal { get; set; }
    public int Failures { get; set; }

    public ValueTask<string?> CheckAsync(Tenant tenant, PaymentView payment, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Refusal);

    public async ValueTask<string?> CompletedAsync(ISql session, Tenant tenant, PaymentView payment,
        CancellationToken cancellationToken)
    {
        await session.ExecuteAsync(tenant, new SqlStatement("INSERT INTO tickets (tenant_id, payment_id) VALUES (@tenant_id, @id)",
            new("tenant_id", tenant.Id), new("id", payment.Id)), cancellationToken);
        if (Failures > 0)
        {
            Failures--;
            throw new IOException("The application could not save.");
        }
        return null;
    }

    public async ValueTask RefundedAsync(ISql session, Tenant tenant, PaymentView payment, CancellationToken cancellationToken) =>
        await session.ExecuteAsync(tenant, new SqlStatement("DELETE FROM tickets WHERE tenant_id = @tenant_id AND payment_id = @id",
            new("tenant_id", tenant.Id), new("id", payment.Id)), cancellationToken);
}

internal sealed class Fixture : IAsyncDisposable
{
    public const string WebhookId = "webhook-1";
    public static readonly Tenant First = new("tenant-a") { Type = "team" };
    public static readonly Tenant Other = new("tenant-b") { Type = "team" };
    public static readonly Tenant Closed = new("tenant-c") { Type = "closed" };
    public static readonly Uri Origin = new("https://a.example.test");

    private Fixture(ITransactionalSql sql, string database, string schema)
    {
        Sql = sql;
        this.database = database;
        this.schema = schema;
        Emulator = new PayPalEmulator();
        Provider = new PayPalProvider(new HttpClient(Emulator), new PayPalOptions(Emulator.BaseAddress));
        Policies = new([new TenantRule<PaymentPolicy>(TenantScope.ForType("team"), new PaymentPolicy(TenantAccounts: true))]);
        Platform = new(new ProviderAccount("paypal", "sandbox", "emulator-platform", PayPalEmulator.ClientSecret, WebhookId));
        Protector = new SecretProtector(RandomNumberGenerator.GetBytes(32));
        Accounts = new(sql, [Provider], Policies, Platform, Protector);
        Payments = new(sql, Accounts, [Tickets]);
    }

    private readonly string database;
    private readonly string schema;
    public ITransactionalSql Sql { get; }
    public PayPalEmulator Emulator { get; }
    public PayPalProvider Provider { get; }
    public TenantResolver<PaymentPolicy> Policies { get; }
    public PlatformPaymentAccount Platform { get; }
    public SecretProtector Protector { get; }
    public PaymentAccounts Accounts { get; }
    public PaymentService Payments { get; }
    public TicketHandler Tickets { get; } = new();

    public static async Task<Fixture> CreateAsync(string database)
    {
        var schema = "payments_" + Guid.NewGuid().ToString("N");
        ITransactionalSql admin = new PostgresSql(new TenantDatabases(database));
        await admin.ExecuteAsync(First, new SqlStatement($"CREATE SCHEMA {schema}"));
        ITransactionalSql sql = new PostgresSql(new TenantDatabases(database + ";Search Path=" + schema));
        foreach (var script in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "migrations"), "*.sql").Order())
            await sql.ExecuteAsync(First, new SqlStatement(await File.ReadAllTextAsync(script)));
        await sql.ExecuteAsync(First, new SqlStatement("CREATE TABLE tickets (tenant_id TEXT NOT NULL, payment_id UUID PRIMARY KEY)"));
        var fixture = new Fixture(sql, database, schema);
        await fixture.Accounts.SaveAsync(First, Account("emulator-tenant-a"), "owner");
        await fixture.Accounts.SaveAsync(Other, Account("emulator-tenant-b"), "owner");
        return fixture;
    }

    public static SavePaymentAccountRequest Account(string clientId, string? secret = PayPalEmulator.ClientSecret) =>
        new("paypal", "sandbox", "cad", clientId, secret, WebhookId, true);

    public Task<CheckoutResponse> StartAsync(string reference, Tenant? tenant = null,
        PaymentMerchant merchant = PaymentMerchant.Tenant, decimal amount = 25m) =>
        Payments.StartAsync(tenant ?? First, new(merchant, "ticket", reference, "user-1", "Ticket " + reference,
            new Money(amount, "CAD"), Origin, "/paid")).AsTask();

    public async Task<PaymentView> ViewAsync(Guid id, Tenant? tenant = null) =>
        (await Payments.FindAsync(tenant ?? First, id))!;

    public async Task<string> OrderAsync(Guid id, Tenant? tenant = null) => (await ViewAsync(id, tenant)).ProviderOrderId!;

    public async Task<long> TicketsAsync(Guid id) => (await Sql.QueryAsync(First,
        new SqlStatement("SELECT count(*)::bigint FROM tickets WHERE payment_id = @id", new SqlParameter("id", id)),
        row => row.GetInt64(0))).Single();

    public Task<bool> DeliverAsync(EmulatorNotification notification, Tenant? host = null,
        PaymentMerchant merchant = PaymentMerchant.Tenant) =>
        Payments.HandleEventAsync(host ?? First, merchant, "paypal",
            name => notification.Headers.GetValueOrDefault(name), notification.Body).AsTask();

    public async ValueTask DisposeAsync() =>
        await ((ISql)new PostgresSql(new TenantDatabases(database))).ExecuteAsync(First, new SqlStatement($"DROP SCHEMA {schema} CASCADE"));
}
