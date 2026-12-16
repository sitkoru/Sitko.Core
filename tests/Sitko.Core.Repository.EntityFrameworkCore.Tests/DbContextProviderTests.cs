using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sitko.Core.App;
using Sitko.Core.Db;
using Sitko.Core.Db.InMemory;
using Sitko.Core.Db.Postgres;
using Xunit;

namespace Sitko.Core.Repository.EntityFrameworkCore.Tests
{
    public class DbContextProviderTests
    {
        [Fact]
        public void PooledPostgresContextsShareOneConfiguration()
        {
            var builder = Host.CreateApplicationBuilder();
            var calls = 0;
            _ = builder.AddSitkoCore().AddPostgresDatabase<PoolTestDbContext>(options =>
            {
                options.Database = "pool_test";
                options.EnableContextPooling = true;
                options.DisableHealthCheck = true;
                options.AutoApplyMigrations = false;
                options.ConfigureDbContextOptions = (_, _, _) => calls++;
            });
            using var host = builder.Build();
            using var scope = host.Services.CreateScope();
            var direct = scope.ServiceProvider.GetRequiredService<PoolTestDbContext>();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PoolTestDbContext>>();
            using var created = factory.CreateDbContext();

            Assert.Equal("pool_test", direct.Database.GetDbConnection().Database);
            Assert.Equal("pool_test", created.Database.GetDbConnection().Database);
            Assert.Same(direct.GetService<IDbContextOptions>(), created.GetService<IDbContextOptions>());
            Assert.Equal(1, calls);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ClosingScopeReturnsCleanContextToPool(bool disposeAsync)
        {
            var builder = Host.CreateApplicationBuilder();
            _ = builder.AddSitkoCore().AddInMemoryDatabase<PoolTestDbContext>(static options =>
            {
                options.EnableContextPooling = true;
                options.DisableHealthCheck = true;
            });
            using var host = builder.Build();

            PoolTestDbContext firstContext;
            if (disposeAsync)
            {
                await using var scope = host.Services.CreateAsyncScope();
                firstContext = TrackEntity(scope.ServiceProvider);
            }
            else
            {
                using var scope = host.Services.CreateScope();
                firstContext = TrackEntity(scope.ServiceProvider);
            }

            using var nextScope = host.Services.CreateScope();
            var nextContext = nextScope.ServiceProvider.GetRequiredService<IDbContextProvider<PoolTestDbContext>>()
                .DbContext;
            Assert.Same(firstContext, nextContext);
            Assert.Empty(nextContext.ChangeTracker.Entries());
        }

        private static PoolTestDbContext TrackEntity(IServiceProvider services)
        {
            var context = services.GetRequiredService<IDbContextProvider<PoolTestDbContext>>().DbContext;
            _ = context.Add(new PoolTestEntity { Id = 1 });
            _ = Assert.Single(context.ChangeTracker.Entries());
            return context;
        }

        private sealed class PoolTestDbContext(DbContextOptions<PoolTestDbContext> options) : DbContext(options)
        {
            protected override void OnModelCreating(ModelBuilder modelBuilder) =>
                _ = modelBuilder.Entity<PoolTestEntity>();
        }

        private sealed class PoolTestEntity
        {
            public int Id { get; set; }
        }
    }
}
