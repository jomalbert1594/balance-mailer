using BalanceEmailer.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BalanceEmailer.Tests;

internal sealed class SqliteTestDb : IDisposable
{
    private readonly SqliteConnection _connection;
    public ServiceProvider Services { get; }
    public IServiceScopeFactory ScopeFactory => Services.GetRequiredService<IServiceScopeFactory>();

    public SqliteTestDb()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var collection = new ServiceCollection();
        collection.AddDbContext<AppDbContext>(options => options.UseSqlite(_connection));
        Services = collection.BuildServiceProvider();

        using var scope = ScopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        Services.Dispose();
        _connection.Dispose();
    }
}

internal sealed class FakeTimeProvider : TimeProvider
{
    private DateTimeOffset _utcNow;

    public FakeTimeProvider(DateTime utcNow)
    {
        _utcNow = new DateTimeOffset(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc));
    }

    public override DateTimeOffset GetUtcNow() => _utcNow;

    public void AdvanceDays(int days) => _utcNow = _utcNow.AddDays(days);
}
