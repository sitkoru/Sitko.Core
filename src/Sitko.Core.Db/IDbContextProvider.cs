using Microsoft.EntityFrameworkCore;

namespace Sitko.Core.Db;

public interface IDbContextProvider<TDbContext> where TDbContext : DbContext
{
    TDbContext DbContext { get; }
}

internal sealed class DbContextProvider<TDbContext> : IDbContextProvider<TDbContext>, IDisposable, IAsyncDisposable
    where TDbContext : DbContext
{
    public DbContextProvider(IDbContextFactory<TDbContext> dbContextFactory) =>
        DbContext = dbContextFactory.CreateDbContext();

    public TDbContext DbContext { get; }

    public void Dispose() => DbContext.Dispose();

    public ValueTask DisposeAsync() => DbContext.DisposeAsync();
}
